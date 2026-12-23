# 5.4.2.1 Call Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.2.1** Call Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/f7c864a8-8fce-49dc-8347-30dc749d6576).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[CallStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.CallStatementNode.html)|`Simple`|A `Call` statement or a bare call.|

See [**RD-VBAL §3.4.2** Simple Statements](rd-vbal.3.4.2.simple-statements.md) and
[**RD-VBAL §3.5.2** Instruction](rd-vbal.3.5.2.instruction.md).

Without `Call`, blanks then parentheses right after what the statement calls begin its arguments: `F (2)` calls `F` with the parenthesized argument `(2)`, which is passed by value
([**RD-VBAL §5.6.6** Parenthesized Expressions](rd-vbal.5.6.6.parenthesized-expressions.md)). In an expression, the parentheses are the argument list of what is before them: `Call F (2)` calls `F` with `2`, and `F (1) = 2` is an
assignment to `F(1)` ([**RD-VBAL §5.6.13** Index Expressions](rd-vbal.5.6.13.index-expressions.md)).

## Static Semantics

What a call statement calls is a `Sub` or a `Function`, of the workspace, of a library or a `Declare`. A variable, a constant or a property is none,
and a call statement written on one is a compile error, with `Call` or without, as it is in **MS-VBA** (recorded in Excel):

|What the statement names|Example|Outcome|
|---|---|---|
|A variable or a constant of the procedure, a parameter included|`Dim x As Long` … `x (1)`, `x`, `Call x`|[`VBC09364`](../diagnostics/vbc09364.md) _Expected Sub, Function, or Property_|
|A variable or a constant of a module, bare or qualified|`Count (1)`, `Globals.Count (1)`, `Call Count`|[`VBC09370`](../diagnostics/vbc09370.md) _Expected procedure, not variable_|
|A property of an object of a known class, of the target of a `With` block, or of a module|`t.Value`, `Call t.Value()`, `t.Item 1`, `Call t.Item(1)`, `.Value`, `Here`|[`VBC09345`](../diagnostics/vbc09345.md) _Invalid use of property_|
|A variable of an object, without `Call`|`Dim c As New Collection` … `c (1)`|Valid: the statement calls the object's default member.|
|A variable of a class of the workspace whose default member is a `Property Get`, given arguments|`h (1)`, `Call h(1)`|[`VBC09345`](../diagnostics/vbc09345.md) _Invalid use of property_|
|A field of an object, given arguments without `Call`, of a class of the workspace whose default member is a `Property Get`|`x.Child 1`|[`VBC09370`](../diagnostics/vbc09370.md) _Expected procedure, not variable_|
|With `Call`, an argument list that a `Property Get` with no parameters cannot take|`Call t.Bags(1)`, where `Bags` returns an object|Valid: the arguments index the object it returns, and the statement calls that object's default member ([**RD-VBAL §5.6.13**](rd-vbal.5.6.13.index-expressions.md)).|

A `Variant` is no object: a call statement on one is the error, whatever it holds. A variable hides a procedure of the same name in the procedure that
declares it, so `P (1)` in a procedure that declares `Dim p As Long` is `VBC09364`, though the module has a `Sub P`.

## Runtime Semantics

A `Call` statement or a bare-call statement whose callee is a bare name (`Foo`, `Foo(...)`, `Call Foo(...)`) invokes
it through a callable binding
([ICallableBindingFactory](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Bindings.ICallableBindingFactory.html)):

|Callee|Invoked through|
|---|---|
|A procedure of the workspace|[IProcedureInvoker](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IProcedureInvoker.html)|
|A member with an external target (a standard-library member)|[IExternalDispatcher](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IExternalDispatcher.html) ([**RD-VBAL §6.0** Standard Library](rd-vbal.6.0.standard-library.md))|

The unparenthesized argument form of a bare-call statement (`Foo 1, 2`, `p.Grow 2`) and a callee reached through a member access (`obj.Foo`, `Call obj.Foo(1)`) are invoked the
same way: a member of an object, of a module (`Strings.LenB`) or of a project (`VBA.LenB`) is a callee like any other
([**RD-VBAL §5.6.12**](rd-vbal.5.6.12.member-access-expressions.md)).

A statement with arguments on a variable of an object (`c (1)`, `c 1`) calls the object's default member with them, and discards what it returns. On
`Nothing` it is run-time error [`VBR00091`](../diagnostics/vbr00091.md), and on an object with no default member
[`VBR00438`](../diagnostics/vbr00438.md).
A default member that is a `Property Get` of a class of the workspace is not called, as in **MS-VBA**: in the forms of Static Semantics the statement is a
compile error. Any other statement without `Call`, on an object bound late included, is run-time error [`VBR00450`](../diagnostics/vbr00450.md).

A property named on an object bound late (`Dim o As Object` … `o.Value`, `Call o.Value`, `o.Item 1`) is run-time error
[`VBR00450`](../diagnostics/vbr00450.md) _Wrong number of arguments or invalid property assignment_, and its `Property Get` is not called, as in **MS-VBA**.

A bare reference to a `Sub` or a `Function` invokes a procedure the same way
([**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md),
[**RD-VBAL §5.6.10** Simple Name Expressions](rd-vbal.5.6.10.simple-name-expressions.md)).

A callee's run-time error propagates like any other run-time error. The callee's error result
([RuntimeSemanticsEvaluationResult](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Shared.RuntimeSemanticsEvaluationResult.html)) is
converted back into an `Error` outcome by the caller's `ExecuteCall`.

### External calls and interceptors

Every call of a member that is not the workspace's passes the session's interceptors
([IExternalCallInterceptor](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IExternalCallInterceptor.html)) before it
is made: a member of the standard library or of a referenced library, a `Declare`, the creation of a library's object, and an object obtained by name with
`CreateObject` or `GetObject`. The execution policy is the first of them. Each one lets the call through, refuses it or answers it, and the first to refuse
or answer it decides: the ones after it don't see the call. The host gives the others with the session's outside world
(`ExternalWorld.Interceptors`), so the code a debugger evaluates while the program waits passes them too.

A mathematical or conversion function whose argument raises an error, such as `Abs(X / 0)`, isn't called, so no interceptor sees it. Nor does an
interceptor see such a function given a date out of range.

An answered call is not made. In its place:

1. The arguments the answer names are written: the variable, the array element or the field given to a `ByRef` parameter, or the `String` variable given
   to a `Declare`. The value is coerced to the variable's type. Every other argument keeps its value.
2. The answer's error is raised at the call, where a handler can trap it, with its number, source and description.
3. Without an error, the call returns the answer's result, coerced to the member's declared type. A function answered with no result returns the default
   value of its type.

A value that cannot be coerced raises the error of the coercion, such as error 13 (Type mismatch). An answered creation makes an object that no library holds,
so the interceptor answers the calls of its members too. An answer names an argument by its position in the call, so it cannot write one variable among those
given to a `ParamArray`, or to a member of an object bound late.

## Implementation

- A `Simple` instruction is dispatched by its statement type through
  `RDCore.Runtime.Semantics.Statements.IStatementRuntimeSemanticsProvider`
  ([**RD-VBAL §3.5.4** Execution](rd-vbal.3.5.4.execution.md)); `ExecuteCall` handles a `CallStatementNode`.
- `RDCore.Runtime.Execution.RuntimeProcedureInvoker` is the `IProcedureInvoker` implementation.
- `RDCore.Runtime.Execution.RuntimeCallableBindingFactory` is the `ICallableBindingFactory` implementation. A member
  that carries [SymbolProperties](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.Abstract.SymbolProperties.html)`.ExternalTarget`
  is bound to the external dispatcher; any other member is bound to the procedure invoker.
