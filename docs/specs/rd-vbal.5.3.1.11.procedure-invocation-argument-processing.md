# 5.3.1.11 Procedure Invocation Argument Processing

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.3.1.11** Procedure Invocation Argument Processing](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/1fb9af32-fc48-4c4f-998a-ed8047048ca5).

Procedures are invoked through
[IProcedureInvoker](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IProcedureInvoker.html).
`RDCore.Runtime.Execution.RuntimeProcedureInvoker` is the `IProcedureInvoker` implementation.

`IProcedureInvoker` and [CallableBindingHandle](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Bindings.CallableBindingHandle.html)
are the call contract: given a procedure symbol, a resolver, and arguments, run the procedure.
`RuntimeProcedureInvoker` implements the call: frame setup, `ByVal`/`ByRef` parameter binding,
function result values, and the call-depth guard. See
[**RD-VBAL §3.5.5** Placement and Licensing](rd-vbal.3.5.5.placement-and-licensing.md).

## Invocation Sites

Each of these invokes a procedure through `IProcedureInvoker`:

|Site|Described in|
|---|---|
|A `Call` statement, or a bare call statement|[**RD-VBAL §5.4.2.1** Call Statement](rd-vbal.5.4.2.1.call-statement.md)|
|A bare reference to a `Sub`, `Function` or `Property Get`|[**RD-VBAL §5.6.10** Simple Name Expressions](rd-vbal.5.6.10.simple-name-expressions.md)|
|An [IndexExpressionNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Expressions.IndexExpressionNode.html) whose `Callee` is a bare name resolving to a `Sub`, `Function` or `Property Get`|[**RD-VBAL §5.6.13** Index Expressions](rd-vbal.5.6.13.index-expressions.md)|

An index expression whose `Callee` is a bare name is checked for a procedure before the general recursive
`Evaluate(Callee)`. An index expression with a procedure `Callee` is the only shape that recurses (e.g.
`Foo(n - 1)`, even from within `Foo`'s own body).

## Static Semantics

Omitting an argument with a comma (`Foo(1, , 3)`) is legal MS-VBA for a parameter of any declared type.
MS-VBA defers argument-type validation to run time: it never rejects an omitted argument at compile time.

> [!NOTE]
> **Not implemented.** No diagnostic flags `IsMissing` used on a non-`Variant` parameter, for which `IsMissing` always
> returns `False` (see [Omitted Arguments and IsMissing](#omitted-arguments-and-ismissing)).

### Object parameters

MS-VBA refuses a number or a `String` given to a parameter declared as a class or as `Object` at compile time, and so does RD-VBA for a procedure of the
workspace. Each row was observed in Excel (64-bit).

|Argument|Parameter|MS-VBA|
|---|---|---|
|A literal `Integer`, `Long` or `String` (`5`, `"x"`)|`ByVal` or `ByRef`|Compile error: Type mismatch|
|A `Long` variable|`ByVal`|Compile error: Type mismatch|
|A `Long` variable|`ByRef`|Compile error: ByRef argument type mismatch|
|A `Variant` variable or an element of a `Variant` array (a `ParamArray` included), whatever it holds|`ByRef`|Compile error: ByRef argument type mismatch|
|A `Variant` variable|`ByVal`|Compiles|
|`Empty`, `Null`, `Nothing`, what a function returns as `Variant`, an object of any class|`ByVal` or `ByRef`|Compiles|

A value that compiles and is neither `Nothing` nor an object of the parameter's type is a run-time error (424 or 13).

RD-VBA accepts other numbers, constants and expressions. Of a library member's object parameter, it refuses only a `Variant` variable given `ByRef` to a
parameter declared as a class.

### Array parameters

An array parameter (`ByRef a() As Long`) is a second name for an array of its element type, which it must be given. MS-VBA refuses anything else at compile
time, with "Type mismatch: array or user-defined type expected", and so does RD-VBA. Each row was recorded in Excel (64-bit, en-US);
a named argument (`Count(a:=v)`) is checked as a positional one is.

|Argument, to `a() As Long` unless noted|MS-VBA|
|---|---|
|A `Long()` variable; an array field of a record (`r.A`); what a function or a `Property Get` of an object declared as its class returns, declared `As Long()`|Runs|
|A `Box()` to a `Box()`; a fixed-size `Variant()` to a `Variant()`; an array of an `Enum` to an array of that `Enum`, or of another `Enum`|Runs|
|An `Integer()`, a `Variant()`; a `Collection()` to an `Object()`; what a function returns, declared `As Integer()`|Compile error|
|An array of an `Enum` to a `Long()`, a `Long()` to an array of an `Enum`: the element types are matched as declared, every `Enum` being the same one, and an `Enum` is not a `Long` here|Compile error|
|A `String * 3` array to a `String()`|Compile error|
|A member of an `Object` or a `Variant` (`o.Arr`), which is late-bound, and so a `Variant`|Compile error|
|A `Variant`, whatever it holds: a variable, a `ByVal` `Variant` parameter, one in parentheses, an element of a `Variant` array; to a `Variant()`, a `TPair()` or an array of no declared type too|Compile error|
|What `Array` returns, to a `Variant()`; what `Split` returns, to a `Variant()` or a `String()`: both are declared `Variant`|Compile error|
|A scalar (`Dim n As Long`)|Compile error|
|An array in parentheses (`Count((c))`, `c` a `Long()`, and the statement `Takes (c)`): a value, and no array variable|Compile error|

The array parameters of the standard library are checked as a procedure's are: `IRR` given a `Variant`, or a `Double()` in parentheses, is the
same compile error, and `IRR(d)` of a `Double()` runs (recorded in Excel). A `ParamArray` is not checked here.
Of a `Declare`d procedure's parameters, only a `Long()` given an array of an `Enum`, a variable or a record's field, is checked: the same compile error.

### A ParamArray given late

A `ParamArray` written as an argument of a member of an `Object` or a `Variant` is a compile error, "Invalid ParamArray use" ([**VBC09305**](../diagnostics/vbc09305.md)),
though the member's parameters are not known. Each row was recorded in Excel (64-bit, build 16.0.20625), where `p` is `ParamArray p() As Variant`:

|Statement|MS-VBA|
|---|---|
|`o.Fill p`, `o` an `Object` or a `Variant`|Compile error|
|`Call o.Fill(p)`, `x = o.Fn(p)`, `o.Fill a:=p`, `With o: .Fill p: End With`|Compile error|
|`h.Thing.Fill p`, `o.Two "k", p`, `If o.Fn(p) + 1 > 1`, `o.Item(p) = 1`|Compile error|
|`o.Fill (p)`: a value, of which the member is given a copy|Runs|
|`o.One p(0)`: an element|Runs|

## Runtime Semantics

A procedure invocation runs these steps:

1. `RuntimeExpressionEvaluator.MapArguments` maps the arguments to the parameters (see
   [Argument Mapping](#argument-mapping)).
2. The argument-evaluation loop of `RuntimeExpressionEvaluator` produces one argument per parameter: a
   `ParamArray` collection, an `Optional` parameter's default, a `ByRef` reference, or a Let-coerced copy (see
   [Optional Parameters](#optional-parameters), [ParamArray](#paramarray) and
   [ByVal and ByRef Binding](#byval-and-byref-binding)). The arguments are evaluated in the order MS-VBA evaluates
   them (see [Order of Evaluation](#order-of-evaluation)).
3. `RuntimeProcedureInvoker` looks up the callee's own lowered body by symbol.
4. `RuntimeProcedureInvoker` pushes a fresh [ICallStackFrame](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ICallStackFrame.html)
   for the callee. Exceeding the call-depth limit raises run-time error 28.
5. For a `Function` or `Property Get`, `ICallStackFrame.ReturnValue` is seeded to the default value of the
   declared return type.
6. Each parameter is bound on the callee's frame: by reference through `CallStackFrame.PushByRef`, or to a fresh
   value binding.
7. `RuntimeProcedureInvoker.HoistLocals` creates the procedure's `Dim` and `Static` locals.
8. The callee's body runs through the same `ProcedureExecutor`, with `RuntimeEvaluationContext.Scope` set to the
   procedure's own `Uri`.
9. `RuntimeProcedureInvoker` reports the callee's outcome back to the caller (see [Return Value](#return-value)).

### Order of Evaluation

**MS-VBAL §5.3.1.11** binds the parameters left to right and does not say when the expression of each argument is evaluated.
RD-VBA evaluates the arguments of a call in the order MS-VBA does (observed in Excel). A `RaiseEvent` has
[an order of its own](#arguments-of-a-raiseevent). The arguments are counted by the parameters
they are given to, named arguments included, and the last argument is the last one given.

1. The arguments that are calls are made first, left to right, except the last argument. The calls inside an argument that is an
   expression are made with them, and the rest of that argument is evaluated in step 3.
2. In a call statement, the calls inside the arguments of the target's member calls are made next: the member the target calls,
   then its owner, while each is a member of an object bound early. The walk stops at a function, an element of an array, a member
   bound late, and the owner of a function call.
3. The other arguments are evaluated right to left, the last one first. The last argument is evaluated in its place, even when it
   is a call.
4. The rest of the target of a member call is evaluated last, after what the arguments read. Its error, 91 (Object variable not set)
   for `Nothing`, 424 (Object required) for a `Variant` that holds a value that is not an object, or 438 (Object doesn't support
   this property or method) for an object with no such member, is raised after the arguments are evaluated, so an argument's error
   comes first: on `Nothing`, `O.Take1 1 / 0` raises 11 (Division by zero), and `O.Take1 F()` calls `F` before it raises 91. A call
   of an object's default member is the same: `O(1 / 0)` raises 11 when `O` is `Nothing` or has no default member, and `O(F())`
   calls `F` before it raises 91 or 438.
5. When the statement is over, what its calls returned is freed: first the objects (an object a call returned as an object, or
   one `New` made), then the `Variant`s that hold objects. Each group is freed in the order it is held in: the order it was made
   in, except that a call puts what it is given whole after what was given to the calls and members inside its arguments and its
   target. What a call is given whole is an object or a `Variant` a call returned, or an object `New` made, given as an argument
   or as the target; it is held in the order of the parameters, then the target's. An array or a record that holds objects is
   freed with the `Variant`s.

   With `Tagged` returning a new object and `Pick` returning its first argument,
   `Pick(Tagged("a"), Tagged("b")).Pair(Tagged("c"), Tagged("d"))` frees `b`, then `c` and `d`, then `a`, which `Pick` returned.

A member call bound late, on an object declared `Object` or on a `Variant`, evaluates its arguments left to right as they are written,
in place of steps 1 and 3, whether any of them is a call or none is, and the first argument that raises an error stops the rest. An
assignment to such a member is the call statement of its accessor, so its arguments are evaluated before its value. A variable, an
element or a field given as an argument is passed as itself, so a call among the arguments after it changes what the member reads.
So does a call the target makes. An expression of numeric variables is read before such a call, as by a member bound early.
An arithmetic argument is stored in the type of its expression before it is let-coerced to the parameter's type
([**RD-VBAL §5.6.9.3** Arithmetic Operators](rd-vbal.5.6.9.3.arithmetic-operators.md#extended-intermediates)).
With `O` declared `Object`, `B` declared as the class, and `X` at `0`:

|Code|Late bound (`O`)|Early bound (`B`)|
|---|---|---|
|`R = O.Sum2F(1 / X, Vl("b", 2))`|raises 11 (Division by zero); `Vl` is not called|calls `Vl`, then raises 11|
|`R = O.Sum2F(1 / 0, CLng("x"))`|raises 11|raises 13 (Type mismatch)|
|`O.Item(1 / 0) = CLng("x")`|raises 11|raises 13|
|`O.Item(CLng("x")) = 1 / 0`|raises 13|raises 11|

A call is a `Function`, `Sub` or `Property Get` called, a member of an object (a public variable of an object included), or a
function of the standard library. `New` is not a call. The standard library evaluates `Len`, `LenB`, `InStr`, `InStrB`, `StrComp`, `Abs`,
`Sgn`, `Int`, `Fix`, `CBool`, `CByte`, `CCur`, `CDate`, `CDbl`, `CInt`, `CLng`, `CLngLng`, `CLngPtr`, `CSng`, `CStr` and `CVar`
inline, as MS-VBA compiles them: none of them is a call. `UCase$`, `Mid$`, `Format$`, `Sqr` and `CDec` are calls.

With `Bump` adding 10 to the variable it is given by reference, and `a` at `1`:

|Code|Evaluated|Given|
|---|---|---|
|`Sum2(a, Bump(a))`|`Bump(a)`, then `a`|`11`, `11`|
|`Sum2(a + 0, Bump(a))`, `Sum2((a), Bump(a))`, `Sum2(CLng(a), Bump(a))`|`Bump(a)`, then the first argument|`11`, `11`|
|`Sum2(Sqr(a), Bump(a))`|`Sqr(a)`, then `Bump(a)`|`1`, `11`|
|`Sum2(Bump(a), Bump(a))`|left to right|`11`, `21`|

In a call statement, `B.KidS(i).KidS(m).Take2 j, v`, where `i`, `m`, `j` and `v` are calls and `i` and `m` return `1` and `2`,
evaluates `j`, `m`, `i` and `v` in that order, then the target's `KidS(1)` and `KidS(2)`, then calls `Take2`.

#### Arguments of a RaiseEvent

The arguments of a `RaiseEvent` are evaluated left to right, in place of steps 1 and 3 (observed in Excel). The first one that raises
an error stops the rest.

- An argument given to a `ByVal` parameter is evaluated and converted at its place, so a call in an argument after it doesn't change what the
  handlers are given.
- A variable, an element or a field given to a `ByRef` parameter is found at its place and passed as itself, so the handlers read what later
  calls leave in it.
- [An object variable of another type](#an-object-variable-of-another-type) and a fixed-length `String` given to a `ByRef` parameter are copied
  at their place, and set back after the last handler returns. The variable then holds what the handlers leave in the parameter, whatever a call
  in a later argument assigned to it.
- Any other argument of a `ByRef` parameter is evaluated at its place, and the handlers share a copy of it. A
  [public variable named as a member](#a-public-variable-of-an-object), such as `Me.M`, is one.

With `F` adding 1 to the variable it is given by reference and returning it, and `i` at `0`:

|Code|Parameters|Given|
|---|---|---|
|`RaiseEvent V(i, F(i))`|`ByVal Long`|`0`, `1`|
|`RaiseEvent R(i, F(i))`|`ByRef Long`|`1`, `1`|
|`Two i, F(i)`, a call|`ByVal Long`|`1`, `1`|

**RD-VBA differs from MS-VBA** for a `String`, `Variant`, object or class variable given to a `ByVal` parameter, when a call in a later
argument assigns the variable. MS-VBA can give the handler memory the call freed: a `String` reads as another text, and a `Variant` or an
object can end the program. RD-VBA gives the text, value or object the variable held before the call.

An object given to a handler is not destroyed before the last handler returns, even when a later argument or a handler lets go of every
variable that holds it.

### Argument Mapping

`RuntimeExpressionEvaluator.MapArguments` maps named arguments and `Optional` parameters by the two-pass
argument-mapping algorithm of **MS-VBAL §5.3.1.11**:

1. Each argument is mapped to a parameter:
   - Positional arguments map to parameters left to right.
   - A [NamedArgumentNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Expressions.NamedArgumentNode.html) maps to its
     parameter by name.
   - A [MissingArgumentNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Expressions.MissingArgumentNode.html) mapped to a
     non-`Optional` parameter raises error 448. Error 448 is checked during argument mapping, per
     **MS-VBAL §5.3.1.11**; it is not part of the general error-449 sweep that follows.
   - An extra positional argument beyond the parameter count raises error 450.
   - Positional arguments from a trailing `ParamArray` parameter's position onward are collected by that
     parameter (see [ParamArray](#paramarray)).
2. A general sweep follows argument mapping, and raises error 449 for a non-`Optional` parameter that has no
   argument mapped to it.

The errors are listed in [Run-time Errors](#run-time-errors).

### Optional Parameters

An unmapped `Optional` parameter takes the value `RuntimeExpressionEvaluator.OmittedArgument` gives it, from
[VBParameterSymbol](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBProject.VBParameterSymbol.html)`.DefaultValue`, the parameter's
own default-value clause ([**RD-VBAL §5.3.1.5** Parameter Lists](rd-vbal.5.3.1.5.parameter-lists.md)):

|The `Optional` parameter|Value bound to it when it is unmapped|
|---|---|
|Declares a default other than `Nothing`|The default, reduced as a `Const`'s constant expression is (once, however many calls omit it), then Let-coerced to the parameter's declared type as an argument would be: `Optional v As Variant = 5` holds an `Integer`, and `Optional b As Byte = 300` is error `6`.|
|Declares a default of `Nothing`|`Nothing`, Set-assigned: a class or `Object` parameter takes it as it is, and a `Variant` holds it. A parameter of any other type is Let-coerced from it, and gets that coercion's error.|
|Declares no default|The declared type's default value; for a `Variant`, Missing (see [Omitted Arguments and IsMissing](#omitted-arguments-and-ismissing)).|
|Is a `Compare` of the standard library that takes the calling module's `Option Compare` (`SymbolProperties.DefaultsToOptionCompare`)|`vbTextCompare` where the calling module compares as `Text`, `vbBinaryCompare` otherwise ([**RD-VBAL §6.1.2.11** Strings](rd-vbal.6.1.2.11.strings.md#compare-and-option-compare)).|

A default that cannot be reduced or Let-coerced is the error of the call that omits it, and the procedure is not
called. A call's argument binding, the call a Let-coercion makes to an object's default member (`s = o`), the
defaults `VarType` and the `Is` functions call a default member with, and those of a member `CallByName` calls all
take it from the same method. An unmapped `Optional` parameter has no caller expression to alias, so it is never a
reference binding.

`CallByName` gives an argument it is not given what a call written in source gives it: the declared default, or Missing
for a `Variant` that declares none, as **MS-VBA** does (recorded in Excel). A declared default that cannot be its
parameter's value (`Optional b As Byte = 300`) is the error of the `CallByName` call.

### Omitted Arguments and IsMissing

In MS-VBA, `IsMissing`
([**MS-VBAL §6.1.2.7.1.6** IsMissing](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/9ec6f6f1-14a6-458e-9024-05dd0d9afb26))
depends on an omitted argument's parameter being `Variant` (see
[**RD-VBAL §6.1.2.7** Information](rd-vbal.6.1.2.7.information.md)):

- The value of an omitted argument is a `VT_ERROR` `Variant` carrying `DISP_E_PARAMNOTFOUND`.
- `IsMissing` always returns `False` for a non-`Variant` parameter, without raising an error. Only a `Variant`
  can hold the `DISP_E_PARAMNOTFOUND` sentinel.

RD-VBA models that value as Missing
([VBMissingValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBMissingValue.html)), an `Error` value of code `448` with a
type of its own:

- An omitted `Variant` parameter with no default holds Missing, and `IsMissing` of it is `True`. So is `IsMissing` of a
  `ParamArray` that collected nothing.
- Missing Let-coerced to any declared type but `Variant` is error `13`, as is a caller's Missing passed on to a typed
  parameter.
- `Print` writes it as `Error 448`.
- A standard-library member is given a Missing argument as left out ([Standard Library Calls](#standard-library-calls)).

### ParamArray

The arguments passed to a `ParamArray` parameter are collected by
`RuntimeExpressionEvaluator.CollectParamArrayArguments`.

- A trailing [ParamArrayParameterSymbol](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBProject.ParamArrayParameterSymbol.html)
  collects every positional argument from its own position onward (**MS-VBAL §5.3.1.11**), instead of mapping
  1:1.
- `RuntimeExpressionEvaluator.CollectParamArrayArguments` collects the arguments into a fresh, 0-based array of
  `Variant`.
- Each element is a `ByRef` `Variant` parameter (**MS-VBAL §5.3.1.5**: the param array "behaves as if it was an array
  whose elements were 'byref' &lt;positional-param&gt; elements whose declared types were Variant"). An argument that is a
  variable - a name, an element of an array, an element of another `ParamArray` - is passed by reference: the element
  *is* the variable, and what the procedure assigns to it, the variable is assigned. See [Elements that are variables](#elements-that-are-variables).
- Any other argument - a literal, an expression, a variable in parentheses (`Bump (n)`) - is Let-coerced to `Variant`, the
  same way any other `ByVal` argument is Let-coerced to its parameter's declared type (see
  [**RD-VBAL §5.5.1.2** Runtime semantics](rd-vbal.5.5.1.2.runtime-semantics.md)), and the element is a copy.
- A `ParamArray` parameter is never targetable by name.
- A `ParamArray` parameter is always considered satisfied, even with nothing collected: it receives an empty
  array, not error 449.

`Call Callee(100)` against a `ParamArray rest()` parameter with no arguments left over collects an empty array
whose `Size` is 0. An empty `ParamArray` array has a non-positive storage size, and takes the
`SessionStorage.TryAllocate` non-positive-size path, like `Nothing`, `Null`, `Empty` and an uninitialized array.

A `ParamArray` call with nothing left over is the most common `ParamArray` call shape, which is why zero-size
storage is supported. See [**RD-VBAL §2.3.1.2** Session Services](rd-vbal.2.3.1.2.session-services.md).

#### Elements that are variables

An element given a variable keeps the variable's declared type, as MS-VBA does (recorded in Excel):

|Given|In the procedure|After the call|
|---|---|---|
|`Dim n As Variant: n = 1`|`a(0) = a(0) + 1`|`n` is 2.|
|`Dim n As Long: n = 1`|`a(0) = a(0) + 1`|`n` is 2, and still a `Long`.|
|`Dim n As Long`|`a(0) = "7"`|`n` is 7: the value is Let-coerced to the variable's type.|
|`Dim n As Long: n = 1`|`a(0) = "abc"`|Error 13; `n` is still 1.|
|`Dim s As String`|`a(0) = 3.5`|`s` is `"3.5"`.|
|`Dim v As Variant`|`Set a(0) = New Collection`|`v` holds the collection.|
|`Dim x(2) As Long`, `Bump 0, x(1)`|`a(1) = a(1) + 1`|`x(1)` is written.|
|`n`, passed on as `Bump b(0)` from another `ParamArray b()`|`a(0) = a(0) + 1`|`n` is written.|
|`Dim c As Box`, a class with a default property|`a(0) = 96`|The default property of the object is 96. Error 438 when the class has none, and 91 when `c` is `Nothing`.|
|`Dim s As String * 3`|`a(0) = "abcd"`|`s` is `"abc"`.|
|`Dim x() As Long`, or `Dim x(1) As Long`|`a(0)(0) = 88`|`x(0)` is 88: the element is the caller's array.|

Read, the element is a `Variant` holding the variable's value as its declared type: `TypeName(a(0))` of a `Long` is
`Long`. The element's cell is a [VariantReferenceBindingHandle](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Bindings.VariantReferenceBindingHandle.html)
over the variable's own cell. An assignment to the element is coerced to the type it gives
(`VariantReferenceBindingHandle.DeclaredTypeOf`), and an object the variable holds is the variable's to let go of, not the
array's. A record is given as a copy.

A field of a record, and an element of an array, are variables too. `Choose`, `Switch` and `VBA.Array` return a copy of an array they are given.

An assignment to an element that is an array assigns the caller's whole array:

|Assigned|To a resizable array|To an array with fixed bounds|
|---|---|---|
|An array of the same element type, or a `Variant` that holds one|The caller's array is a copy of it, with its bounds.|Error [458](../diagnostics/vbr00458.md)|
|Anything else|Error 458|Error 458|
|An object, with `Set`|Error 13|Error 13|

The caller's array is unchanged when there is an error.

> [!NOTE]
> MS-VBA raises no error for an array assigned to an element that is an array with fixed bounds, and leaves zeros in the caller's array (observed in Excel).
> RD-VBA raises error 458.

#### When a variable is read

A later argument of the same call can assign a variable given before it: `Show c, Swap(c)`. What the element reads depends on the variable and on the
procedure, as in MS-VBA (recorded in Excel):

|Variable|Given to a procedure of a standard module, `VBA.Array`, `Choose` or `Switch`|Given to a member of a class, or through `CallByName`|
|---|---|---|
|Declared as a class, or a fixed-length `String`|What it held where the argument is written|What the later argument assigned|
|Any other|What the later argument assigned|What the later argument assigned|

What the procedure assigns to the element is assigned to the variable in every case. What the variable holds after the call otherwise is described in
[**RD-VBAL §5.3.1.5** Parameter lists](rd-vbal.5.3.1.5.parameter-lists.md#a-variable-a-later-argument-changes).

#### Elements given to a server

A member of a server called late-bound takes its arguments as a `ParamArray` ([**RD-VBAL §6.0**](rd-vbal.6.0.standard-library.md#late-bound-calls)).
An element that is a variable is given to the server by reference (`VT_BYREF`), as the type the variable is declared, and
what the server writes into it is the variable's, as MS-VBA passes it.

A variable given to a by-reference parameter of a class a library declares is passed the same way. In both cases:

|Given to the server|Passed|After the call|
|---|---|---|
|A `Variant` that is `Empty`|By reference|The variable holds what the server wrote: a value, an object, `Nothing`, `Null` or an array.|
|The same, to an `Optional` parameter|By reference: the argument is given, not left out|The same.|
|A variable that holds an array or `Nothing`|By value|The variable is unchanged.|
|A fixed-length `String`, to a `ParamArray`|By value|The variable is unchanged.|
|A literal, an expression, `(v)`, a property's result, a public variable of an object (`o.V`)|By value|There is no variable to write.|

An argument that is left out, or a variable that holds a missing argument, is still left out for the server.

> [!NOTE]
> **Not implemented.** What a server writes into an array variable, or into a variable that holds `Nothing`, does not reach the variable.

### ByVal and ByRef Binding

`ByRef` parameter binding follows **MS-VBAL §5.3.1.11**. A parameter is bound `ByVal` unless both of these hold:

1. the parameter is declared `ByRef`; and
2. the argument-evaluation loop of `RuntimeExpressionEvaluator` resolves the argument to an addressable,
   writable variable whose declared type exactly matches the parameter's declared type, or the parameter's
   declared type is `Variant`.

An object variable of another type than a `ByRef` class or `Object` parameter is the exception to condition 2: see
[An object variable of another type](#an-object-variable-of-another-type).

An `Enum` is the declared type `Long`
([**RD-VBAL §5.2.3.4**](rd-vbal.5.2.3.module-declarations.md#5234-enum-declarations)), so a variable of an `Enum`
exactly matches a parameter declared `Long` or as another `Enum`, and a `Long` variable a parameter of an `Enum`. Early bound, an
array of an `Enum` does not match an array parameter of `Long`, nor an array of `Long` one of an `Enum`: the element
type is not mapped. Late bound, each is bound to an array parameter of the other, as in MS-VBA.
An array of an `Enum` matches an array parameter of any `Enum`, its own or another. An array of another element type given to an array parameter is a compile
error; see [Array parameters](#array-parameters).

A `LongPtr` is the type it is an alias of ([**RD-VBAL §2.4.1**](rd-vbal.2.4.1.intrinsic-types.md#longptr)): `LongLong` in a
64-bit environment, `Long` in a 32-bit one. A variable declared as either name exactly matches a parameter declared as the
other, and each name reads and writes the one variable as a value of the aliased type. A variable of any other intrinsic
type is a compile error ([VBC09361](../diagnostics/vbc09361.md)): in a 64-bit environment, a `Long` variable given to a
`LongPtr` parameter is one.

An array's declared type is an array of its element type, whether it was declared with fixed bounds or none: a
fixed-size array (`Dim V(1 To 3) As Long`) passed to a parameter `A() As Long` is bound by reference, as a resizable
one is, and what the callee assigns to its elements is the caller's. The callee can't resize it: a `ReDim` of it is
runtime error 10 ([**RD-VBAL §5.4.3.3**](rd-vbal.5.4.3.3.redim-statement.md)). An `Erase` of it resets its elements,
its bounds kept.

|Parameter|Argument|Binding|
|---|---|---|
|`ByVal`|Any|A fresh, Let-coerced [ValueBindingHandle](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Bindings.ValueBindingHandle.html), which never aliases the caller's storage.|
|`ByRef`|An addressable, writable variable whose declared type exactly matches the parameter's: a name (`x`), that name through its module (`Module1.x`), or an element of an array a variable holds (`arr(1)`, `v(1)`)|A reference binding.|
|`ByRef String`|A fixed-length `String` variable, field or element|A `String` of its own, which is written back when the call returns; see [A fixed-length String](#a-fixed-length-string).|
|`ByRef`|A public variable of an object, named as its member (`obj.Count`, `Me.Count`, `.Count`), or an element of one (`obj.V(0)`)|A copy, as **MS-VBA** passes it; see [A public variable of an object](#a-public-variable-of-an-object).|
|`ByRef`, of any type, of a procedure that is not a `Declare`|A variable declared `WithEvents`|A copy, as **MS-VBA** passes it; see [A `WithEvents` variable](#a-withevents-variable).|
|`ByRef`, declared `Variant`|An addressable, writable variable, of either of those|A reference binding.|
|`ByRef`, declared as a class or `Object`|A variable of a different declared type, a class or `Object`, without `WithEvents`|A variable of the parameter's own, which the argument is Set to when the call returns; see [An object variable of another type](#an-object-variable-of-another-type).|
|`ByRef`|Not recognized as aliasable: an expression, a literal, a variable of mismatched declared type, a read-only target|The same `ByVal`-style Let-coerced copy: **MS-VBAL §5.3.1.11**'s "otherwise" case. Never an error.|
|`Optional`|None (unmapped)|The default value; see [Optional Parameters](#optional-parameters).|
|`ParamArray`|The remaining positional arguments|A fresh, 0-based `Variant` array whose elements given variables are those variables; see [ParamArray](#paramarray).|

A reference binding is made as follows:

1. When a `ByRef` argument is aliasable, the argument is passed as a
   [VBRuntimeReference](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Runtime.VBRuntimeReference.html), which carries the
   variable's address itself.
2. `RuntimeProcedureInvoker` binds the aliased `ByRef` parameter through `CallStackFrame.PushByRef`.
3. `CallStackFrame.PushByRef` creates a name-aliasing binding onto the same address as the caller's
   variable, not a copy.
4. [ISymbolResolver](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ISymbolResolver.html)`.TryGetAddress` and
   `ICallStackFrame.TryGetAddress` resolve the `ByRef`-aliased parameter to the aliased address. See
   [**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md).

A write to a `ByRef`-aliased parameter inside the callee is immediately visible to the caller.

`CallStackFrame.ReleaseAll` never deallocates the address of a `ByRef` alias. The address belongs to its
original allocator; the callee only borrows it.

An element of an array is bound where it is in the block the array's elements are laid out in, at the address
[`VarPtr`](rd-vbal.6.1.2.13.hidden-module.md#varptr) gives it: the parameter reads and writes the element itself. The call site lends the address to the
call and holds the array until the call is over (after every handler, for a `RaiseEvent`). The array is locked for as long as the call runs
([**RD-VBAL §5.4.3.3** ReDim Statement](rd-vbal.5.4.3.3.redim-statement.md)). An element of what a function or a property returns is a value, and is
copied; so is an element passed to a `Declare`d procedure, which the marshaller lays out.

A field of a record (`r.X`, `a(1).X`, `r.Inner.X`) and an element of a fixed-size array field (`r.N(2)`) are bound where they are in the record: at the
record's address plus their offset, which `VarPtr` gives them. A record element of an array is lent to the call as an element is. Several places can
start at one address (`r`, `r.Inner` and `r.Inner.X`), and the type of the variable tells them apart: the parameter's own, or the one a `Variant`
parameter's reference names. The storage reads the place of that type at the address
([ISymbolStorage](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ISymbolStorage.html)`.TryRead`), for the callee's
frame, a library member and a `Declare`d procedure alike.

> [!NOTE]
> **Not implemented.** A field named through a `With` block (`.X` in `With r`) is bound at an address of its own, which the call site gives back once the
> call is over. The parameter reads and writes the field, but `VarPtr` of it is not the field's address.

#### An object variable of another type

A `ByRef` parameter declared as a class or `Object`, given an object variable of a different declared type (a class or `Object`), is a variable of its
own for as long as the call runs (**MS-VBAL §5.3.1.11**):

1. The parameter is Set-assigned what the variable holds. An object it can't hold is runtime error 13, and the procedure is not entered.
2. The procedure runs. Setting the parameter does not change the variable.
3. When the procedure returns, the variable is Set-assigned what the parameter holds, `Nothing` included. An object the variable can't hold is runtime
   error 13, and the variable keeps its object. For a `RaiseEvent`, this happens after the last handler.

The variable can be a local, a module variable, a parameter, a field of a record, an element of an array, or the result variable of the
function that makes the call. A procedure that ends with an error does not set the variable back.

An element of an array, or a field of one, is evaluated again when the procedure returns, and the variable the second evaluation selects is the one that is
Set (observed in Excel). With `a` an array of `Box`, and `Nxt` a function that returns `1`, then `2`:

|Call, to a `ByRef As Object` parameter|In the procedure|Set when it returns|
|---|---|---|
|`Renew a(Nxt())`|The parameter is Set to a new object|`a(2)`, to the new object; `a(1)` keeps its own. `Nxt` runs twice|
|`Look a(Nxt())`|The parameter is only read|`a(2)`, to the object of `a(1)`. `Nxt` runs twice|
|`Move a(K)`|`K` changes|The element the new `K` selects|
|`Grow a(1)`|`ReDim a(1 To 5)`, with `Preserve` or without|Element 1 of the new array, whether the parameter was Set or not|
|`Shrink a(3)`|`ReDim Preserve a(1 To 2)`|No element: error 9 (Subscript out of range)|

An element of a resizable array that the procedure erases (`Erase a`) is error 9 too. That is RD-VBA's own rule: no result of MS-VBA is recorded for it.

#### A `WithEvents` variable

A variable declared `WithEvents` is passed to a `ByRef` parameter as a copy, as **MS-VBA** passes it (recorded in Excel for a parameter of the variable's
own class and for `Object`): it keeps the object it holds and goes on handling that object's events, whatever the parameter is Set to, while the call
runs and after it.

#### A fixed-length String

A fixed-length `String` given to a `String` parameter is given as a `String` made of its characters. When the call returns, the
text is written back, padded with spaces or cut to the length. A call that raises an error writes nothing.

MS-VBA evaluates an element, or a field of one, twice: the calls in it run twice, and the text is written to the element the
second evaluation selects (observed in Excel). RD-VBA does the same. With `a` an array of `String * 4` that
holds `aaaa`, `bbbb`, `cccc` and `dddd`, `rs` an array of records with the same texts in the field `F`, and `Nxt` a
function that returns `0`, then `1`:

|Call|The parameter|Given|`Nxt` runs|Written|
|---|---|---|---|---|
|`Fill a(Nxt())`, `Fill rs(Nxt()).F`|`ByRef`, assigned `"ZZZZ"`|`aaaa`|Twice|`ZZZZ` to element 1|
|`Look a(Nxt())`|`ByRef`, not assigned|`aaaa`|Twice|`aaaa` to element 1|
|`Fill2 a(Nxt())`|`ByVal`, assigned `"ZZZZ"`|`aaaa`|Twice|`aaaa` to element 1|
|`CharUpperA a(Nxt())`|`ByVal`, of a `Declare`|`aaaa`|Twice|`AAAA` to element 1|
|`Len(a(Nxt()))`|The library's|`aaaa`|Once|Nothing|

An element of an array of variable-length `String`s is evaluated once. RD-VBA also evaluates an element of an array that a
`Variant` holds once.

The second evaluation comes when the call returns, for a `Declare`'s `ByRef String` too, and it sees what the procedure
changed (observed in Excel): with `a(K)`, the text goes to the element `K` selects after the call, and a `K` that is
then out of the bounds raises error 9 (Subscript out of range), with nothing written.

An argument given to a procedure's `ByVal String` parameter is written back as well, with the text that was read. When the
procedure assigns the variable itself, that text goes over what it assigned (observed in Excel). With `s` a module's
`String * 4` that holds `old1`, and a procedure that runs `s = "new"`, `s` holds `old1` after `Tidy s`. Parentheses
around the argument change nothing for a `ByVal` parameter (observed in Excel): `s` holds `old1` after `Tidy (s)` too. For a
`ByRef` parameter they make a copy, which is not written back: `s` holds `new`.

The arguments of a call are written back in the order they are written in, named ones too, though they are evaluated in another
order (observed in Excel). Of two arguments that are the same variable, the last one's text stays: with a
`Sub Clean(ByVal x As String, ByRef y As String)` that runs `y = "news"`, `s` holds `news` after `Clean s, s`. The object
variables above are Set in the same order.

#### A public variable of an object

**MS-VBAL §5.6.12** classifies a member access to a public variable of a class as a variable, which a `ByRef` parameter would be bound to by reference.
**MS-VBA** passes a copy instead (recorded in Excel): it implements a public variable of a class as a property of the class's interface, and what a caller is
given of `b.Count` is the value its `Get` returns. What the procedure assigns to the parameter is lost. RD-VBA passes the copy too, and
[**RDC11026**](../diagnostics/rdc11026.md) warns where the code is written so. Neither MS-VBAL nor Microsoft Learn says so.

With `Public Count As Long` in a class `Box`, `b` a `Box`, and `Sub Bump(ByRef n As Long): n = n + 1`:

|Argument|Where|After the call|
|---|---|---|
|`b.Count`|Any module|`b.Count` is unchanged: a copy.|
|`Me.Count`|`Box`'s own code|Unchanged: a copy.|
|`.Count`, in `With b`|Any module|Unchanged: a copy.|
|`o.Count`, `o` an `Object` holding a `Box`|Any module|Unchanged: a copy (late bound).|
|`b.Count`, to `ByRef v As Variant`|Any module|Unchanged: a copy.|
|`Count`|`Box`'s own code|Written: the variable itself.|
|`Globals.Counter`, `Counter`, a standard module's `Public Counter As Long`|Any module|Written: the variable itself, however it is named.|

What takes the argument makes no difference, and an element of a public `Variant` of an object is passed the same way as the variable is. Recorded in Excel,
with `Public V As Variant` holding `Array(1, 2)` and `Public Event Changed(ByRef n As Long)` in `Box`:

|Argument|Given to|After the call|
|---|---|---|
|`b.Count`, `.Count`|A `ParamArray` (`Sub SetFirst(ParamArray a() As Variant)`)|Unchanged: a copy. A local variable given to it is written.|
|`b.C`, `Public C As Currency`|A `Declare`d procedure's `ByRef` parameter (`QueryPerformanceCounter`)|Unchanged: a copy.|
|`t.Count`, `u.Count` (`u` an `Object` holding `t`)|A procedure called late (`o.Twice t.Count`, `o` an `Object` or a `Variant`)|Unchanged: a copy. A local variable given to it is written.|
|`o.Count`, `Me.Count`|The handlers of `RaiseEvent Changed(...)`|Unchanged: a copy.|
|`Count`, a local variable|The handlers of `RaiseEvent Changed(...)`|Written.|
|`b.V(0)`, `.V(0)` in `With b`, `Me.V(0)`|`ByRef x As Variant`|Unchanged: a copy.|
|`.Inner.V(0)` in `With b`, `.V(0)` in `With b.Inner`, `.V(0)` in `With .Inner` in `With b`|`ByRef x As Variant`|Unchanged: a copy.|
|`V(0)`|`ByRef x As Variant`, in `Box`'s own code|Written: the element itself.|

[**RDC11026**](../diagnostics/rdc11026.md) warns of each copy given to a `ByRef` parameter, a `ParamArray`, a `Declare`d procedure and a raised event,
whose parameters are known. [**RDC11029**](../diagnostics/rdc11029.md), a hint, says the same of a copy given to a procedure called late, which may take
the argument `ByRef` or `ByVal`. Neither is raised for a member of an object bound late (`u.Count`), which is not known to be a variable, nor for what a
member of a referenced library is given. An element is flagged only of a `Variant`: of a variable of any other type (`b.Items(1)`, `Items` a `Collection`)
it is what the default member of the object returns, which MS-VBAL passes as a copy too.

A field of a variable of a user-defined type is a variable, however it is named. In a `With` block of a record, a member with no object before the dot is
one of the With block variable (**MS-VBAL §5.4.2.21**), which is the record variable itself when the `With` expression is one, and a nested `With` block of
a field of it, or of an element of an array field of it, holds that record itself. With `r` a `TOuter`, `t` an array of them, and
`Sub BumpLong(ByRef n As Long)`, all of these are written
(recorded in Excel):

|Argument|Where|
|---|---|
|`.X`|`With r` (a `TPair`), `With t(0)`|
|`r.X`, `t(0).X`|Any|
|`.Inner.X`|`With r`, `With t(0)`|
|`.X`|`With .Inner`, in `With r` or `With t(0)`|
|`.A(0)`, `A(1) As Long` a fixed-size array field|`With r`, `With t(0)`|
|`.B(0)`, `B() As Long` a resizable array field|`With r`|
|`.V(0)`, `.V`, `V As Variant` a field holding an array or a number (to a `ByRef` `Variant`)|`With r`|
|`r.A(0)`, `r.B(0)`, `r.Inner.X`, `r.V(0)`|Any|

RD-VBA writes `r.V` too, as it writes `.V` in `With r`.

A field of a record, or an element of a fixed-size array field, given to an `As Any` parameter of a `Declare`d procedure is passed where it is in the
record, named in full or through a `With` block, as MS-VBA passes it (observed in Excel): the function is given the field's address, and what it writes
past the field is in the fields after it. With `A` and `X` two `Long` fields in a row, `RtlMoveMemory r.A, src, 8` writes both.
A field of a record that is a field or an element itself, and an element of a record's fixed-size array field, is given where it is in the variable
that holds it: what the function writes past it is what comes after it there. With `P` a record field before the `Long` field `D`,
`RtlMoveMemory r.P.Y, src, 8` writes `r.P.Y` and `r.D`. A field of an element of a resizable array is given where it is among the array's elements, which
are a block of their own: with `Items()` a resizable array field of records of two `Long` fields, `RtlMoveMemory d.Items(0).Y, src, 8` writes
`d.Items(0).Y` and `d.Items(1).X`. Named through a `With` block, nested or not, the place is where the block found it when it began.
Places in one variable given to the same call are in the same memory: two fields of a record, the record and a field of it, two elements of an array, an
element and a field of another. A copy between them overlaps as `memmove` does: `RtlMoveMemory a(1), a(0), 16` moves the first four elements of a
`Long()` one place up.

A `ByRef` parameter that was given an element or a field is that element or field to a `Declare`d procedure too, through any number of calls, when it
is given by reference to an `As Any` parameter or to one of its type. With `first` a `ByRef` parameter given `a(0)`, `RtlMoveMemory first, src, 100`
writes `a(0)` and the elements after it. Such a parameter gives the function its value alone, and nothing around it, when it was given:

- a field, other than the first, of a record that holds a fixed-length `String`;
- a place in a record that holds an object or a resizable array;
- a number or `String` field named through a `With` block (`.X`).

An element of a fixed-size array field named through a `With` block (`.A(0)`) and handed on in this way is given among the elements of its array,
without the fields of the record after it.

An element of an array given by reference to a function of a trusted library that runs in the process that runs the program, to a parameter other
than a `Variant`, is in the array itself while the function runs: the function reads and writes the array's own elements. This is so of an array of
numbers, `Date`s or `Boolean`s, and of records made of these alone; a field of such a record is in the array too. A variable of such a record type,
and a field of it, are given in the variable itself in the same way. The function gets the address of a copy, which the array is given back when the
function returns, when the array is a fixed-size array field of a record, when its elements are any other records, and when the function runs in the
external host.

> [!NOTE]
> **Not implemented.** MS-VBA keeps a 1 that a function leaves in a `Boolean`. In RD-VBA, the `Boolean` element or field holds `True` (`-1`) after the
> call, for any value but 0.

A `ByVal String` parameter of a `Declare`d procedure gives what the function wrote in its buffer back to a `String` variable, an element of a `String`
array, a `String` field of a record, and a fixed-length `String`, which keeps its length. A `Variant` that holds a `String`, and an element of a `Variant`
array, keep what they held, as in MS-VBA. So does an element of a `String` array that a `Variant` holds. Parentheses around the argument change none of
this: `(s)` is given back as `s` is ([**RD-VBAL §5.2.3.5**](rd-vbal.5.2.3.module-declarations.md#5235-external-procedure-declaration)).

The `ByVal` and `ByRef`-fallback copy is made by a direct Let-coercion call, since there is no addressable
symbol to Let-assign through. A Let-assignment to the function result variable makes the same lower-level call,
for the same reason; see [**RD-VBAL §5.4.3.8** Let Statement](rd-vbal.5.4.3.8.let-statement.md).

> UDT values **must** be passed by reference (`ByRef`). See
> [**RD-VBAL §2.5.2.1.3** User-Defined Type (UDT) Values](rd-vbal.2.5.2.1.3.udt-values.md).

### Standard Library Calls

- The evaluator coerces every argument of an external (standard library) call to the parameter's declared type
  on the way in.
- A standard library member's `Variant` parameter accepts its argument.
- An argument left out is filled in as any procedure's is ([Optional Parameters](#optional-parameters)). A typed
  optional whose default C# cannot state carries it in its declaration
  (`StdLibDefaultAttribute`), and a `Compare`
  that takes the calling module's `Option Compare` is marked
  (`StdLibOptionCompareAttribute`; see
  [**RD-VBAL §6.0.1** Symbol Injection](rd-vbal.6.0.standard-library.md#attributes)).
- An omitted `Variant` optional, Missing, reaches the member as left out (`null`), and so does a caller's Missing passed
  on. An explicit `Empty` reaches it as `Empty`.
- A host that calls the library directly has what it leaves out filled in from the member's declaration: a typed
  optional takes its declared default, a `Compare` the declared `vbBinaryCompare`, and a `ParamArray` an empty array. A
  Missing it passes for an optional argument is filled in the same way. A required argument left out is error `5`, and
  the member is not called.

> An external call carries runtime values rather than typed ones, so the declared type a member was called
> with is recovered when the call is dispatched. See [**RD-VBAL §6.0** Standard Library](rd-vbal.6.0.standard-library.md)
> and [**RD-VBAL §6.1.2.11** Strings](rd-vbal.6.1.2.11.strings.md) (`Len` / `LenB`).

### Frame Setup

- `RuntimeProcedureInvoker` looks up the callee's own lowered body by symbol, and pushes a fresh
  `ICallStackFrame` for the callee.
- `RuntimeCallStack` enforces a call-depth limit, in `OnBeforeTryPush`. Exceeding the call-depth limit raises
  run-time error 28, "Out of stack space".
- The `Me` value is pushed to the stack frame of an instance member call as any parameter is. See
  [**RD-VBAL §5.6.11** Instance Expressions](rd-vbal.5.6.11.instance-expressions.md).
- Each invocation of a `Function` or `Property Get` gets a fresh function result variable
  ([**MS-VBAL §5.3.1** Procedure Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/227005ad-78fb-479f-8145-fa3b8b610386)),
  modeled as `ICallStackFrame.ReturnValue`, a single per-activation slot. `ReturnValue`
  is seeded to the default value of the procedure's declared return type before the procedure body runs. See
  [**RD-VBAL §5.3.1.6** Subroutine and Function Declarations](rd-vbal.5.3.1.6.subroutine-and-function-declarations.md).
- **MS-VBAL** procedure invocation step 4 reads: "create the function result variable and any procedure extent
  local variables declared within the procedure". RD-VBA implements it for `Dim` and `Static` locals as well as
  for the function result variable: `RuntimeProcedureInvoker.HoistLocals` walks the procedure's `Locals`
  immediately after parameter binding, before the body runs. See
  [**RD-VBAL §5.4.3.1** Local Variable Declarations](rd-vbal.5.4.3.1.local-variable-declarations.md).
- `RuntimeProcedureInvoker` always sets `RuntimeEvaluationContext.Scope` to the invoked procedure's own `Uri`
  for the whole activation.
- `RuntimeProcedureInvoker` runs the callee body through the same `ProcedureExecutor` as the caller. See
  [**RD-VBAL §3.5.4** Execution](rd-vbal.3.5.4.execution.md).

### Return Value

`RuntimeProcedureInvoker` reports the callee's outcome back to the caller:

|Callee outcome|Invocation result|
|---|---|
|`ExitProcedure`, from a `Function` or `Property Get`|A successful result: the value of its own function result variable.|
|`ExitProcedure`, from a `Sub`|A successful result: [VBVoidValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.VBVoidValue.html).|
|`Error`|A [RuntimeSemanticsEvaluationResult](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Shared.RuntimeSemanticsEvaluationResult.html) error.|

A `Function` or `Property Get` return value is held in `ICallStackFrame.ReturnValue`, which models the function
result variable. `RuntimeProcedureInvoker` reads `frame.ReturnValue` back once `ExitProcedure` is reached, and
reports it as the call's result.

The read-back happens however `ExitProcedure` was reached: an explicit
`Exit Function`/`Exit Property`, or falling off the end of the body. See
[**RD-VBAL §5.4.2.18** Exit Function Statement](rd-vbal.5.4.2.18.exit-function-statement.md) and
[**RD-VBAL §5.4.2.19** Exit Property Statement](rd-vbal.5.4.2.19.exit-property-statement.md).

The caller's own `ExecuteCall` turns a callee's `RuntimeSemanticsEvaluationResult` error back into an `Error`
outcome. A nested call's runtime error therefore propagates as any other runtime error does; see
[**RD-VBAL §5.4.4.1** On Error Statement](rd-vbal.5.4.4.1.on-error-statement.md).

### Run-time Errors

|Condition|Run-time error|
|---|---|
|A `MissingArgumentNode` (an argument omitted with a comma) is mapped to a non-`Optional` parameter. Checked during argument mapping.|448 (Named argument not found)|
|After argument mapping, a non-`Optional` parameter other than a `ParamArray` has no argument mapped to it.|449 (Argument not optional)|
|An extra positional argument goes beyond the parameter count, and there is no trailing `ParamArray` parameter.|450 (Wrong number of arguments or invalid property assignment)|
|Pushing the callee's frame exceeds the call-depth limit (`RuntimeCallStack.OnBeforeTryPush`).|28 (Out of stack space)|

## Implementation

|Type or member|Role|
|---|---|
|`IProcedureInvoker`, `CallableBindingHandle`|The call contract (**RDCore.SDK**).|
|`RDCore.Runtime.Execution.RuntimeProcedureInvoker`|The `IProcedureInvoker` implementation (**RDCore.Runtime**).|
|`RuntimeExpressionEvaluator.MapArguments`|Argument mapping; errors 448, 449 and 450.|
|`ArgumentOrder`|The order the arguments of a call are evaluated in, and the target's member calls a call statement makes ahead of its last argument (`TargetCallsIn`).|
|`StdLibInlineAttribute`|Marks a standard-library function MS-VBA evaluates inline, which is not a call.|
|`ObjectReferences.SettleCall`|Puts the objects a call's arguments and target made in the order they are freed.|
|`CompiledActivation.SettleCall`|The same, for a call compiled code makes, more than one of whose arguments and target hold objects.|
|`RuntimeExpressionEvaluator.CollectParamArrayArguments`|`ParamArray` collection.|
|`RuntimeExpressionEvaluator.OmittedArgument`|The value an unmapped `Optional` parameter takes, wherever an omitted argument is filled in.|
|`RuntimeExpressionEvaluator.ProcedureInvoker`, `RuntimeExpressionEvaluator.LetCoercionProvider`|Settable properties, not constructor parameters.|
|`CallStackFrame.PushByRef`|Binds an aliased `ByRef` parameter.|
|`CallStackFrame.ReleaseAll`|Frees the frame's storage, never a `ByRef` alias's address.|
|`RuntimeCallStack.OnBeforeTryPush`|Enforces the call-depth limit; error 28.|
|`ICallStackFrame.ReturnValue`|The function result variable.|
|`ICallStackFrame.TryGetAddress`, `ISymbolResolver.TryGetAddress`|Resolve a `ByRef`-aliased parameter to the aliased address.|
|`VBParameterSymbol.DefaultValue`|An `Optional` parameter's default-value clause.|
|`ParamArrayParameterSymbol`|A trailing `ParamArray` parameter.|
|`VBRuntimeReference`|An aliasable `ByRef` argument: the variable's address itself.|
|`ValueBindingHandle`|A `ByVal` (or `ByRef`-fallback) parameter's fresh binding.|

`RuntimeExpressionEvaluator.ProcedureInvoker` is settable because `RuntimeProcedureInvoker` needs a
`ProcedureExecutor` built from a `StatementRuntimeSemanticsProvider` built from the same
`RuntimeExpressionEvaluator`: the evaluator must exist before its invoker can be built. See
[**RD-VBAL §2.3.1** Composition Root](rd-vbal.2.3.1.composition-root.md).
