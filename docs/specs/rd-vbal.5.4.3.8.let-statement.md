# 5.4.3.8 Let Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.3.8** Let Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/ce2a98d4-2625-4cb7-982c-5c58e568cd18).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[AssignmentStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.AssignmentStatementNode.html) (`Kind`: `ImplicitLet` or `ExplicitLet`)|`Simple`|`[Let] lExpression = expression`. The `Target` of an `AssignmentStatementNode` is always an `lExpression`; see [**RD-VBAL §3.0.2** Node Types](rd-vbal.3.0.2.node-types.md).|

The target of an implicit Let is never the `Print` of an object with an output list, since an l-expression has none: `Debug.Print x = 0` is the
print of the comparison `x = 0` ([**RD-VBAL §5.4.5.8** Print Statement](rd-vbal.5.4.5.8.print-statement.md)). `Let Debug.Print x = 0`, with
the explicit `Let`, is still a Let statement whose target is an `ObjectPrintExpressionNode`, and it does not run.

See [**RD-VBAL §3.4.2** Simple Statements](rd-vbal.3.4.2.simple-statements.md).

## Static Semantics

For a predeclared class `Widget`, `Widget.Size = 3` is valid: it assigns a member of the object the default
instance variable holds. See [**RD-VBAL §3.1.1** Attributes](rd-vbal.3.1.1.attributes.md) (`VB_PredeclaredId`).

The target is a variable, a property, or the result of the function or property the statement is in. **MS-VBAL
§5.4.3.8** makes the statement invalid when the target "is classified as a value" and its declared type is not a class
or `Object`, which is so of a constant, or is classified as a function that is not the enclosing procedure and whose
declared type is not a class, `Object` or `Variant`. Assigning to a constant - one the standard library declares
(`vbCrLf`, `vbSunday`), a `Const` of a module or of a procedure, or a member of an `Enum`, by its name, qualified by its
project or its module, or qualified by the `Enum` that declares it, a library's or the workspace's
(`VbDayOfWeek.vbSunday`, `Colour.Red`) - is [`VBC09346`](../diagnostics/vbc09346.md) (`AssignmentToConstantNotPermitted`),
and the module does not load. A constant or a function of the library is [`VBC09333`](../diagnostics/vbc09333.md)
(`VariableRequired`) as the target of an `LSet` or an `RSet` statement or the control variable of a `For` or a
`For Each` loop, each of which must be a variable (**MS-VBAL §5.6.16.6**; see
[**RD-VBAL §5.6.16.6** Bound Variable Expressions](rd-vbal.5.6.16.constrained-expressions.md#56166-bound-variable-expressions)):
`LSet Err = "x"` is refused.

A function named as the target outside its own body - one of the library, of the workspace, or a `Declare`, by its name
or qualified by its module - is a call of it, and so is a property of a module that has no `Property Let`, the
library's (`Now`, `Timer`) as the workspace's: what it returns is assigned through its default member. As in MS-VBA
(recorded in Excel), what cannot be called so is a compile error, and the module does not load:

|Target|Error|Example|
|---|---|---|
|A function whose declared type is neither a `Variant` nor an object|[`VBC09355`](../diagnostics/vbc09355.md) _Function call on left-hand side of assignment must return Variant or Object_ - before what its parameters are|`Left$ = "x"`, `F = 6` of a `Function F() As Long`, a `Declare`d function|
|A property of a module of such a type|[`VBC09341`](../diagnostics/vbc09341.md) _Can't assign to read-only property_|`Timer = 5`|
|One that takes an argument|[`VBC09339`](../diagnostics/vbc09339.md) _Argument not optional_|`Left = "x"`, `Strings.Left = "x"`, `Environ = "x"`|

A property of a standard module that has a `Property Let` is assigned by invoking its `Property Let` with the value, by its bare name or through its
module. An indexed one takes the target's arguments before the value: `Scaled(2) = 5` and `Module1.Scaled(2) = 5` invoke
`Property Let Scaled(ByVal i As Long, ByVal v As Long)` with 2 and 5.

An array is assigned an array, or a `Variant` that may hold one (and a `Byte()` a `String`, **MS-VBAL §5.5.1.2.6**). A fixed-size array is assigned nothing,
and a resizable array - declared (`Dim a() As Long`), or implicitly by a `ReDim` - no number, `String` (but a `Byte()`'s), `Boolean` or `Date`: both are
[`VBC09360`](../diagnostics/vbc09360.md) _Can't assign to array_, as in MS-VBA (recorded in Excel), before what the value would be Let-coerced to: `a = 5` of a
`Dim a() As Variant` is refused. A `Variant` that holds no array is error 13 when the statement runs.

The array parameter of a `Property Let` isn't given a fixed-size array either, whatever its element type (`h.P = f` after `Dim f(1) As Long`), where a
resizable array variable is (`d = f`); nor is the default property's `Property Let` (`h = f`): [`VBC09360`](../diagnostics/vbc09360.md), at the value,
as in MS-VBA (recorded in Excel). A `Property Let` that takes a `Variant` is given one, and so is a `ByRef` array parameter of a `Sub` or a `Function`.
Late bound (`o.P = f` with `o As Object`), the `Property Let` is given one.

What passes is called when the statement runs, given the arguments written after it, if any (`G() = 6`,
`Left("ab", 1) = "x"`): what it returns is assigned through its default member (`Err = 5` assigns `Err.Number`), and
what returns no object is error `424` (`Command = "x"`, `Now = 5`, a `Variant` function of the workspace). A function of
the workspace assigned inside its own body is its result; a variable named like a member of the library is the
variable. A name written with a type-declaration character is what its identifier names (**MS-VBAL §5.6.10**): after
`Dim Left$`, or inside a `Function Left$`, `Left$ = "x"` is not refused, and assigns the variable or the result when it
runs.

A member of an object is held to the same rules, early-bound, as in MS-VBA (recorded in Excel):

|Target|Error|Example|
|---|---|---|
|A function of an object whose declared type is neither a `Variant` nor an object, with no argument|[`VBC09355`](../diagnostics/vbc09355.md) _Function call on left-hand side of assignment must return Variant or Object_|`c.Count = 3` of a `Collection`|
|A `Sub` of an object, or of a module named through it, with arguments or without|[`VBC09340`](../diagnostics/vbc09340.md) _Expected Function or variable_|`Err.Clear = 1`, `c.Remove(1) = 5`, `Module1.DoIt = 1`|

A `Sub` named by its bare name compiles in MS-VBA, and is not refused.

A `Let` never calls a `Property Set`. Early-bound, `c.Value = 5` is [`VBC09345`](../diagnostics/vbc09345.md) _Invalid use of property_ when `Value` has a
`Property Set` and neither a `Property Let` nor a `Property Get`, whatever is assigned, as in MS-VBA (recorded in Excel). Through an `Object` or a
`Variant`, it compiles.

In the class's own project, a `Private` `Property Let` changes the error of an early-bound `Let` of the property through an object: see
[**RD-VBAL §5.3.1.1** Procedure Scope](rd-vbal.5.3.1.1.procedure-scope.md).

## Runtime Semantics

The executor dispatches a Let-assignment statement to its statement runtime semantics: Let-assignment is one of
the statement kinds the `Simple` statement provider handles
([**RD-VBAL §3.5.4** Execution](rd-vbal.3.5.4.execution.md)).

1. `StatementRuntimeSemanticsProvider.ExecuteLetAssignment` evaluates the value expression. A target that is a call has its arguments and the value
   evaluated first ([Order of evaluation](#order-of-evaluation)).
2. `ExecuteLetAssignment` passes the value to `LetAssignmentEvaluator`, which assigns it to the target:

|Target|Assignment|
|---|---|
|The bare name of a `Function` or a `Property Get`, from within its own body|Assigns the `ReturnValue` slot (the function result variable) instead of the general symbol table. The value is Let-coerced directly. See [Function result variable](#function-result-variable).|
|A UDT field|Let-coerces the value to the field's own declared type, and writes the field's cell. See [UDT fields](#udt-fields).|
|A variable|Assigns through the `"__let_op"` Let-assignment operator: Let-assignment reuses the operator pipeline.|

The Set statement does not use the operator pipeline; see
[**RD-VBAL §5.4.3.9** Set Statement](rd-vbal.5.4.3.9.set-statement.md). Let-coercion is described in
[**RD-VBAL §5.5.1.2** Runtime semantics](rd-vbal.5.5.1.2.runtime-semantics.md).

### Order of evaluation

**MS-VBAL §5.4.3.8** does not say when the parts of the target are evaluated against the value. RD-VBA evaluates them in the order MS-VBA does
(observed in Excel), for a target that is not a call: a variable, an element of an array, a field of a record, an element of an array a record holds.

- The value is evaluated first, then the target's index lists, from the last list back to the first, each left to right.
- `a(i, j) = v` evaluates `v i j`; `rs(i).Items(j) = v` evaluates `v j i`; `rs(i).Kids(k).Items(j) = v` evaluates `v j k i`.
- A value that raises an error leaves the target unevaluated. A subscript out of range is raised once every list is evaluated.

A path through records is one reached from a variable, a variable named through its module, or the record of a `With` block, through fields of records
and elements of arrays of records (`LetAssignmentEvaluator.IndexListsOfARecordPath`).

A target that is a call (a property, a public variable of an object, a default member given arguments, an element of an array a `Variant` holds)
is assigned as the call statement of its accessor, the value its last argument. Its arguments and the value are evaluated as the arguments of a call
statement are ([**RD-VBAL §5.3.1.11** Order of Evaluation](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#order-of-evaluation)),
and the target's object after them (`LetAssignmentEvaluator.IsAnAccessorCall`). The object is evaluated once: `GetBox().V(1) = 5` calls `GetBox` once.

- `b.Item(i) = v` evaluates `i v`, then `b`; `Tg(t).Item(i) = v` evaluates `i v t`; `o(i).Item(j) = v` evaluates `j v i`.
- `b.Kid(i).Item(j) = v` evaluates `j i v`, then `b.Kid(i)`: the calls in the arguments of a property the object is reached through come before the value.
- An object that is `Nothing` raises error 91 once the arguments and the value are evaluated.

### Targets of a class

A Let of a value to a target declared as a class or `Object` assigns the default property of the object the target holds, as naming that
property after the target would. This holds for a variable, `Me`, a public variable of an object, a field of a record and an element of an array.

| The target holds | Result |
|---|---|
| An object whose class has a default property with a `Property Let` | The property is assigned, whether or not it has a `Property Get`. |
| `Nothing`, declared `As New` | The target is given its object first, and that object's property is assigned. |
| `Nothing` | Error 91. |
| An object whose class has no default property | Error 438. |
| An object whose default property can only be read, and returns no object | Error 451. Where the target is declared `Object`, the `Property Get` runs first, and an error it raises is the statement's. |
| An object whose default member is a function that can be called with no argument | Error 438 when the target is declared as a class; error 450 when it is reached late-bound. |

A default property that has a `Property Let` and no `Property Get` is assigned with the arguments the target is given: `h = 5`, `h(1) = 5` and
`GetH()(1) = 5` call it, early-bound or late-bound (observed in Excel). Through an `Object`, an argument that it takes and the target does not give is
error 449. It has no value to read: `x = h(1)` is the compile error [VBC09345](../diagnostics/vbc09345.md) where `h` is declared as the class, and `x = o`
and `x = o(1)` are error 450 where `o` is an `Object`.

A target declared as an interface class has the default property of that class: the Let runs the `Property Let` that the object's class implements it with
([**RD-VBAL §5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md)), whatever default member the object's own class has. This holds for a
variable, and for a public variable of an object early-bound, late-bound and by `CallByName` (observed in Excel).

A public variable of a class or `Object` (`h.VO = v`, `o.VO = v`, `CallByName h, "VO", VbLet, v`) may hold an object of a class module that cannot take
the value: its class has no default property (error 438), or its default member is a `Property Get` that returns no object, with no `Property Let` (error 451).
The value is then looked at first (observed in Excel):

| Value | Error |
|---|---|
| `Nothing` | 91 |
| An object whose class has no default member | 438 |
| Anything else | 438 or 451, as the held object's class has it. The `Property Get` runs before the 451, and does not run for the other errors. |

A plain variable declared `Object` that holds an object with such a `Property Get` is error 451 whatever is assigned, `Nothing` and an object with no default
member included, and the `Property Get` runs (observed in Excel).

A target declared as a class that has no default property, or a `Property Get` or a function declared as one, raises error 438 whenever the statement
runs (MS-VBA: 91 when it holds `Nothing`). MS-VBA compiles it, and [RDC11050](../diagnostics/rdc11050.md) reports the statement.

A Let to a variable declared as a class of the project, whose default property has a `Property Get` and a `Property Let`, is refused for the values
below: [`VBC09310`](../diagnostics/vbc09310.md) _Type mismatch_, at the value. The examples are what MS-VBA refuses (recorded in Excel); RD-VBA
refuses the other number types as it does these.

|Value parameter of the default `Property Let`|Value|Example|
|---|---|---|
|`Object`|A number|`h = 5`, `h(1) = 5`; `h = v` with `v` a `Byte`, `Long`, `Currency` or `Double`|
|`Object`|A `String` or a `Boolean`|`h = v` with `v` a `String` or a `Boolean`|
|A number|A resizable array of numbers or of `Variant`, but a `Byte()`|`h = a` after `Dim a() As Long`, `As Double` or `As Variant` (to a `Long`), `As Integer` (to a `Double`)|
|A number|A fixed-size array of numbers, but one of `Byte`|`h = a` after `Dim a(1) As Long` (to a `Long`)|

Any other value compiles, among them a `Variant`, `Empty`, `Null`, an object, a `Date`, a `LongPtr`, an enum member, a `String * n` and text given to
a number. So does any value when the variable is declared `As Object`. What the `Property Let` can't take raises its error when the statement runs.

A default `Property Get` with no `Property Let` is assigned as [Members of an object](#members-of-an-object) describes: when it returns an object, that
object's default member is assigned.

**RD-VBA differs from MS-VBA:** MS-VBA refuses at compile time a Let to a target of a specific class whose default member has no `Property Let`:
"Invalid use of property" when it is a `Property Get` (`os = 5`, `Me = 5`), "Type mismatch" when it is a function (observed in Excel). **MS-VBAL
§5.4.3.8** makes the statement valid, and RD-VBA compiles it: it assigns through a `Property Get`, and raises error 438 for a function, which is not a
default property. Naming the member (`os.S = 5`) or giving it an empty argument list (`os() = 5`) compiles in both.
[RDC11045](../diagnostics/rdc11045.md) reports the statement.

**RD-VBA differs from MS-VBAL:** a function default member reached late-bound, through an `Object` or a `Variant`, is error 450, as MS-VBA raises it
(observed in Excel). **MS-VBAL §5.4.3.8** raises error 438.

### Function result variable

A Let-assignment to the bare name of a `Function` or a `Property Get`, from within its own body, assigns the
`ReturnValue` slot instead of the general symbol table. In a `Property Let` or a `Property Set`, the name is the property
([**RD-VBAL §5.3.1.7** Property Declarations](rd-vbal.5.3.1.7.property-declarations.md)). See
[**RD-VBAL §5.3.1.6** Subroutine and Function Declarations](rd-vbal.5.3.1.6.subroutine-and-function-declarations.md).

- `LetAssignmentEvaluator.Assign` detects a self-reference the same way as
  `RuntimeExpressionEvaluator.EvaluateSimpleName`: by comparing the resolved symbol's `Uri` against
  `RuntimeEvaluationContext.Scope`. `StatementRuntimeSemanticsProvider.ExecuteLetAssignment` reaches it through
  `LetAssignmentEvaluator.Assign`.
- A bare reference to the function result variable never goes through `"__let_op"`. The function result variable
  is not an addressable `Symbol` with an
  [IBindingHandle](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Bindings.IBindingHandle.html).
- The self-reference branch of `LetAssignmentEvaluator.Assign` Let-coerces the assigned value directly.
- That direct Let-coercion is the same lower-level call that `ByVal` and `ByRef`-fallback parameter passing make,
  for the same reason: there is no addressable symbol. See
  [**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md).

### Members of an object

`obj.Member = value` assigns a member of the object `obj` holds (`LetAssignmentEvaluator.AssignObjectMember`). A `Nothing` reference
raises error 91. The member is the `Property Let` declared for it (an indexed one takes the index arguments before the value) or else a
public variable of the class, found through the declared interface when `obj` is declared as one its object's class implements
([**RD-VBAL §5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md)). A public variable is assigned by Let-coercing the value to
its declared type, or through its object's default property when that type is a class (see [Targets of a class](#targets-of-a-class)); with no
such member, error 438 is raised. Late-bound, a property with only a `Property Set` is error 450, whatever is assigned, and the `Property Set` does not run
(observed in Excel). Late-bound, a `Private` or `Friend` `Property Let` runs too, where the property has a `Public` accessor
([**RD-VBAL §5.3.1.1**](rd-vbal.5.3.1.1.procedure-scope.md#runtime-semantics)). A `With` block assigns the same way. A member of an object of a standard-library class
reached late-bound that has no `Property Let` is assigned as MS-VBA's `IDispatch` assigns it: 450 for a read-only property, 438 for a method, and a
member written with arguments invoked, to assign the default member of what it returns
([**RD-VBAL §6.0** Late-Bound Calls](rd-vbal.6.0.standard-library.md#late-bound-calls)).

An arithmetic value of `Single`, `Double` or `Date` operands, let to a member declared a numeric type or `Date`, is converted once, from its 80 bits
([**RD-VBAL §5.6.9.3**](rd-vbal.5.6.9.3.arithmetic-operators.md)), whether or not it makes a call. The type is the member's, or that of the value
parameter of a property that has only a `Property Let`. A member reached late-bound is given the value stored in the type of its expression, and
converted from that (observed in Excel).

An argument of a member of an object declared as a class, an index of its property, or the value let to it, that is such a value past the range of
its own type is converted from its 80 bits where the type that takes it holds it, and raises error 6 before the object is evaluated where it does not
(observed in Excel).

> [!NOTE]
> **Not implemented.** MS-VBA converts the value and the arguments before it evaluates the object: one past the type that takes it raises error 6
> though the object is `Nothing`. RD-VBA evaluates the object first, and can raise 91, for one that is within its own type (a `Double` product given
> to a `Long`), and in a statement that makes no call. MS-VBA also converts the value once in the two cases below, where RD-VBA stores it in the type
> of its expression first:
>
> - a `With` block nested in another whose own expression starts with a dot, on an object (`With .Child`);
> - an indexed `Property Let` with no `Get`, named without its object (`Di(1) = x`).

`Null` given late-bound to a value parameter or an index parameter that is not a `Variant`, of a default property or of one named, is run-time error 13,
where early-bound it is error 94, and the `Property Let` does not run (observed in Excel). A method's argument is the same, in a class of the project as
in one of a library ([**RD-VBAL §6.0** Late-Bound Calls](rd-vbal.6.0.standard-library.md#late-bound-calls)).

#### An object as the value of a property

**RD-VBA differs from MS-VBAL:** an object given to a `Property Let` (or a property of a library object) whose value parameter is a `Variant`, a
class or `Object` is passed as the object, early bound and late bound, as in MS-VBA (recorded in Excel). **MS-VBAL §5.4.3.8** evaluates it as a
simple data value, its default member's value, which for a class or `Object` parameter is a type mismatch (**MS-VBAL §5.5.1.1**) or run-time
error 424 (**MS-VBAL §5.5.1.2.13**; 91 for `Nothing`).

|Value parameter|What it is given|
|---|---|
|`Object`|The object, or `Nothing`, with or without a default member.|
|A class|The object, as a `Set` would give it. An object of another class is run-time error 13.|
|`Variant`|The object, or `Nothing`.|

A value that is not an object, given to a class or `Object` parameter, is a type mismatch: a compile error when its declared type is not `Variant`,
run-time error 424 when a `Variant` holds it, `Null` included, and run-time error 13 late bound. A late-bound `Let` of `Empty`, or of a variable that
holds it, gives `Nothing` instead to a property of a class written in VBA (observed in Excel); the literal `Empty` given to a property of a library's
class is error 13. A property that has both a `Property Let` and a `Property Set` runs
its `Property Let` for a `Let`. A value declared as a class or `Object`, given to a property bound early, is reported as
[`RDC11047`](../diagnostics/rdc11047.md) where the value parameter is a class or `Object`, and as [`RDC11043`](../diagnostics/rdc11043.md) where it
is a `Variant`.

What happens to an object given to a `Variant` parameter is up to the property:

|Property|`Nothing`|An object with a default member|
|---|---|---|
|A `Property Let Item(ByVal v As Variant)` of a class|The parameter holds `Nothing`.|The parameter holds the object.|
|`Scripting.Dictionary.Item`|Run-time error 91.|The default member's value.|
|`Excel.Range.Value`|Run-time error 1004.|Another range of one cell: its value. Another range of several cells: the cells are left `Empty`.|

A value parameter of any other type is given the default member's value. An object with no default member raises run-time error 438 early bound and
run-time error 13 late bound, as the `IDispatch` the call goes through makes it. A Let to a `Variant` variable or a public `Variant` variable of an object assigns the
default member's value, as the specification says.

> [!NOTE]
> **Not implemented.** A `Collection` given to a `Dictionary`'s `Item` raises run-time error -2147467259 (`E_FAIL`), where MS-VBA raises 450: RD-VBA's
> `Collection`, read through `IDispatch` with no argument, answers with the error of a missing argument (449), and MS-VBA's answers with `DISP_E_BADPARAMCOUNT`.

### Elements of an array

`a(i, j) = value`, and `obj.Items(i) = value` when the array is what a public variable of an object holds
(`LetAssignmentEvaluator.AssignArrayElement`), assigns an element in place: the value is Let-coerced to the element type of the array and
written to the element's own cell, and the array is never copied. An element of a class is assigned through its object's default property
([Targets of a class](#targets-of-a-class)). A subscript outside the bounds of the array is error 9. `Set a(i) = obj` does
the same with Set-coercion, and lets go of the object the element held and takes a reference to the one it is given.

What is indexed can be an object - or a `Variant` holding one - rather than an array: `c(1) = value` assigns the object's default member with the
arguments, as `c.Item(1) = value` does, and `Set c(1) = obj` its `Property Set` ([**RD-VBAL §5.6.13** Object
Callee](rd-vbal.5.6.13.index-expressions.md#object-callee)).

The same applies to what a function of a module returns when the function declares no parameters. With a `Function GetO() As Object`, `GetO(1) = value`
calls `GetO` once and assigns the default member of the object it returns with the argument, as `GetO().Item(1) = value` does (observed in Excel). A
function that declares parameters is given the arguments instead, and is assigned through what it returns.

Some members of an object have no `Property Let` to assign through: a function; a `Property Get` declared a class, `Object` or `Variant`, given the
arguments it takes (`c.Item(1) = 5` of a `Property Get Item(ByVal i As Long) As Slot`); and a `Property Get` that takes no argument, given arguments
that index what it returns. Such a member is called, with the arguments written after it, and what it returns is assigned through its default member, as
a function of a module is. A `Property Get` declared another type is error 451. `c(1) = 5` and `c.Item(1) = 5`, with `Dim c As Collection` holding a
number, are error 424; an item that is an object is assigned its own default member, and one that takes an argument is error 438.

Late-bound, through an `Object` or a `Variant`, a `Property Get` with no `Property Let` runs, and the result decides (observed in Excel):

|The `Property Get`|The assignment|
|---|---|
|Raises an error|That error.|
|Returns a value that is not an object, in a `Variant` or not|Error 451.|
|Returns `Nothing`, or an object with no default member|Error 438. A public variable that holds `Nothing`, which has no `Property Get` to run, is error 91.|
|Returns an object with a default member|The default member is assigned: one that can only be read runs its own `Property Get`, then is error 451.|

The `Property Get` does not run when it takes arguments and is given more than that, which is error 451. Nor does a `Property Get` declared a type that
holds no object run on an object of a library's class, unless it takes no argument and is given some.

**RD-VBA differs from MS-VBAL:** **MS-VBAL §5.4.3.8** raises error 451 for a `Property Get` declared `Variant`, and error 450 for a function
declared `Variant`, whatever they return. RD-VBA calls the member and assigns through what it returns, as MS-VBA does (observed in Excel): a `Variant`
that holds a number is error 424, and error 451 when a `Property Get` reached late-bound returned it. [RDC11046](../diagnostics/rdc11046.md) reports the
statement.

A `ReDim` of an array gives it the element type of the variable's declaration (`Dim a() As Long`), including a variable of an object.

### UDT fields

A Let statement assigns a UDT field by Let-coercing the value to the field's own declared type and writing the
field's cell. It writes the cell because a UDT field is not an addressable symbol the way a variable is. A field of a class is assigned
through its object's default property ([Targets of a class](#targets-of-a-class)).

A UDT field is reachable from source code in both directions: a member access reads one, and a Let statement
assigns one. See [**RD-VBAL §5.6.12** Member Access Expressions](rd-vbal.5.6.12.member-access-expressions.md).

VBA copies a UDT on assignment. A copy of a UDT value gets a field store of its own, deep through a nested UDT;
see [**RD-VBAL §2.5.2.1.3** User-Defined Type (UDT) Values](rd-vbal.2.5.2.1.3.udt-values.md).

### A floating-point value that overflowed

A `Single` or `Double` operation that raises 6 or 11 still has the value IEEE-754 arithmetic gave it: an infinity,
or a NaN ([**RD-VBAL §5.6.9.3**](rd-vbal.5.6.9.3.arithmetic-operators.md)). A `Let` statement whose expression is such
an operation assigns that value to its target, then raises the error, when the target is declared `Single` or
`Double`. So does a `Double` past the range of a `Single`, assigned to one: the `Single` is infinite. A target of any
other type, a `Variant` included, is left as it was. `^` raises before anything is assigned.

The target that is assigned is a variable, an element of an array, a field of a record or the result of the function or property the statement is
in. A member of an object, or a property named alone, is left as it was: `Me.D = D * 10` and `h.D = d * 10` raise 6 and assign nothing, where
`D = D * 10` leaves `D` infinite (observed in Excel). A `Let` to a member is the call of its accessor, and the error is raised before the call.

```vb
Dim s As Single, z As Single, v As Variant
s = 3E+38
On Error Resume Next
s = s * 10        ' error 6; s is inf
v = 5: v = s * 10 ' error 6; v is still 5
s = 1 / z         ' error 11; s is inf
s = z / z         ' error 6; s is -nan(ind)
```

MS-VBAL §5.6.9.3.5 states this for a division of two operands declared `Double` only. MS-VBA does it for every
floating-point operation, and RD-VBA follows MS-VBA. As text, an infinity is `inf` or `-inf`, and a NaN is
`-nan(ind)`: MS-VBAL §5.5.1.2.4 has `1.#INF` and `-1.#IND`, which MS-VBA doesn't show.

### Other statements that Let-assign

|Statement|Shares|
|---|---|
|`For` (`ForOpener`)|Let-assigns the loop counter to `start-value` through the same Let-assignment machinery a `Let` statement uses. See [**RD-VBAL §5.4.2.3** For Statement](rd-vbal.5.4.2.3.for-statement.md).|
|`Input #`, `Line Input #`, `Get`|Let-assign through `LetAssignmentEvaluator.Assign`, to a variable (also named through its module), an array element or a record's field. See [**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md).|

### Targets reached through a `Variant`

`ReDim`, `Erase`, `Mid`, `LSet` and `RSet` evaluate the subscripts of their target once, with one exception. A target indexed through a `Variant`
(`v(1)(F())`, `Module1.v(F())`, or `Recs(F()).V(1)` where the field `V` is a `Variant`) calls `F` more than once. An element of the array that a `Variant`
variable holds, `v(F())`, calls `F` once. A `Mid` statement with a target of the first
kind raises error 9, for an index past the end, after its operands are evaluated.

## Implementation

|Type or member|Role|
|---|---|
|`RDCore.Runtime.Semantics.Statements.StatementRuntimeSemanticsProvider.ExecuteLetAssignment`|Evaluates the value expression and passes it to `LetAssignmentEvaluator`.|
|`RDCore.Runtime.Semantics.Statements.LetAssignmentEvaluator.Assign`|Assigns an evaluated value to the target: the function result variable, a UDT field, or a variable through `"__let_op"`.|
|`LetAssignmentEvaluator.IndexListsOfARecordPath`|The index lists of a target that is a path through records, the last first: evaluated before the path is navigated.|
|`LetAssignmentEvaluator.IsAnAccessorCall`|Whether a target is a call of an accessor, whose arguments and value are evaluated before its object (`RuntimeExpressionEvaluator.WithAccessorArgumentsFirst`).|
|`LetAssignmentEvaluator.IsAssignedInPlace`|Whether a target is where its value is stored: a floating-point value that overflowed is assigned to it.|
|`LetAssignmentEvaluator.EvaluatePlace`|The subscripts of a target that a statement reads and then writes (`ReDim`, `Erase`, `Mid`, `LSet`, `RSet`, `For`, `Get`), evaluated once for both ([exception](#targets-reached-through-a-variant)).|
|`LetAssignmentEvaluator.TryResolveTarget`|Resolves the symbol of a target that is a name.|
|[OperatorSymbolNames](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.Operators.OperatorSymbolNames.html)`.BinaryAssignmentValueOp`|The name of the `"__let_op"` Let-assignment operator (**RDCore.SDK**).|
|[ICallStackFrame](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ICallStackFrame.html)`.ReturnValue`|The function result variable.|
