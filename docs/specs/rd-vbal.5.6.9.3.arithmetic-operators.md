# 5.6.9.3 Arithmetic Operators

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3** Arithmetic Operators](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/e070115f-8d40-40cf-ac6d-ab18b9c6c906).

## Runtime Semantics

Arithmetic operators are simple data operators
([**RD-VBAL §5.6.9.2** Simple Data Operators](rd-vbal.5.6.9.2.simple-data-operators.md)):

- They validate their operands through `OperatorRuntimeSemantics.LetCoerceNonNullOperand`.
- An integral or fixed-point result is computed in the effective type's own representation, never through a `Double`
  intermediate: `Long` in a 32-bit `int`, `Currency` and `Decimal` in `decimal`.
- A `Single`, `Double` or `Date` result of operands of declared types is computed in the 80-bit extended format, as
  [extended intermediates](#extended-intermediates) describes.

Arithmetic runs in a _checked_ context. An integral or fixed-point result that does not fit the effective type raises
`Overflow` rather than wrapping or silently narrowing. A floating-point value is an overflow where it is stored as a
`Single` or `Double` and that is not finite: `s = s * 10` raises 6 for a `Single` of `3E+38`. So is a result that is
no number (NaN) of operands that are numbers: infinity less infinity. An operation of an infinity is otherwise
IEEE-754's, with no error: infinity plus one is infinity, and an infinity compares as one.

|Condition|Run-time error|
|---|---|
|An integral or fixed-point result does not fit the effective type.|6 (Overflow)|
|A floating-point value stored as a `Single` or `Double` is past its range.|6 (Overflow)|
|A floating-point result of operands that are numbers is NaN.|6 (Overflow)|
|A floating-point number other than zero is divided by zero.|11 (Division by zero)|

The error carries the value IEEE-754 arithmetic gave the operation, and a `Let` assignment of it to a `Single` or
`Double` variable (not to a member of an object) assigns it before raising the error: after `s = s * 10`, `s` is infinite
([**RD-VBAL §5.4.3.8**](rd-vbal.5.4.3.8.let-statement.md#a-floating-point-value-that-overflowed)). MS-VBAL
§5.6.9.3.5 says this of a division of operands declared `Double`; MS-VBA does it for every floating-point
operation, and RD-VBA follows MS-VBA.

### `Decimal` operands

`+`, `-`, `*` and `/` with a `Decimal` operand have the effective type `Decimal` when the other operand is a number of any
type, a `Boolean`, a `String`, a `Date` or `Empty`, on either side. No `Double` is on the way:
`CDate(2) * CDec("1.0000000000000000000001")` is the `Decimal` `2.0000000000000000000002`. With `Null` the result is
`Null`. An operand that no `Decimal` holds (`1E+300`) is 6, and a divisor that converts to the `Decimal` 0 (`1E-30`,
`Empty`) is 11, a zero dividend included.

**RD-VBA differs from MS-VBAL** (observed in Excel): MS-VBAL §5.6.9.3.4 multiplies a `Date` by a `Decimal` in `Double`, and
§5.6.9.3.5 divides a `Decimal` by or into a `Double`, a `String`, a `Currency` or a `Date` in `Double`.

### Extended intermediates

MS-VBAL §5.6.9.3 lets an implementation "perform floating point operations with a higher-precision than the effective
value type (such as an 'extended' or 'long double' type)". MS-VBA does: it computes them as an x87 floating-point unit
does, in 80 bits - a 64-bit significand and a 15-bit exponent - and RD-VBA computes them the same way
(`Float80`). An expression of `Single`, `Double` and `Date`
operations whose operands have declared types is computed operation after operation in that format, a `Single`'s
included, and rounded where its value is stored. So:

- `(d * 10) / 10` is `1E+308` for a `Double` of `1E+308`, with no overflow: the intermediate `1E+309` is a value.
- `0.1 + 0.2 - 0.3` is `2.77555756156289E-17`, where an evaluation in `Double` gives `5.55111512312578E-17`.
- `s + 1 - s` is `1` for a `Single` of `16777216`, which no `Single` arithmetic gives.

Where the value goes decides what it is rounded to:

|The value is…|It is…|
|---|---|
|Let-coerced to a declared numeric type: a variable, an element, a field, a parameter of a procedure bound early, a function's result, a `For` bound, a subscript, a `ReDim` bound, a condition, an operand of `\`, `Mod`, `^`, `And` and the other logical operators, `CLng` and the other conversions to a number.|Converted to that type from its 80 bits: `e = s + 1` assigns `16777217` to a `Double`, and `2.5 + 2^-60` is `3` as a `Long`.|
|Held as itself: by a `Variant`, written as a `String` (`CStr` included), made a `Decimal`, the selector of a `Select Case`.|Stored as the type of the expression first: a `Single` `s + 1` held by a `Variant` is `16777216`.|
|Given as an argument to a call bound late (on an object declared `Object` or on a `Variant`), `CallByName` included.|Stored as the type of the expression first, then let-coerced to the parameter's type: for a `Single` `s` of `1`, `s / 3` gives a `Double` parameter `0.333333343267441`, where a call bound early gives it `0.333333333333333`.|
|Compared.|Rounded to the precision of the comparison's effective type, in the extended range: `d * 10 > 0` is `True`, and `1 + 2^-60 > 1` is `False`.|
|Given to `Abs`, `Int`, `Fix`, `Sgn`.|Computed on as it is.|
|Given to `CDbl`, or `CSng`.|Rounded to a `Double` - an infinity past its range, an overflow pending - and, by `CSng`, to the precision of a `Single`.|

> [!NOTE]
> **Not implemented.** In a `With` block nested in another whose own expression starts with a dot, on an object (`With .Child`), the interpreter takes a late-bound call reached through the block as bound early, and converts its argument from the 80 bits.

An invalid operation and a division by zero do not stop the evaluation: the exception is pending until the value is
stored, and the error raised then. `(1 / z) - (1 / z)` assigns a NaN and raises 11, for `z` zero - a division by zero
is raised before an invalid operation or an overflow.

An operation with an operand declared `Variant` is MS-VBA's `Variant` arithmetic, which rounds each result to its type
(below): a typed operand of it is stored as its own type for it.

When an operand is declared `Variant`, an overflowing result is evaluated again in a wider type instead
([**RD-VBAL §5.0** Semantics](rd-vbal.5.0.semantics.md)); a result no `Double` holds is still 6. A `Date` result past the range of a
`Date` is that `Double`, even where a `Long` would hold it (`#12/31/9999#` in a `Variant`, plus 1, is the `Double` 2958466), as in MS-VBAL §5.6.9.3 and in
MS-VBA.

An operand that is an object has the value its default member returns, and is a `Variant` operand when an `Object` or a `Variant` holds the
object, or the default member returns a `Variant` ([**RD-VBAL §5.6.9.2**](rd-vbal.5.6.9.2.simple-data-operators.md#runtime-semantics)).

**RD-VBA differs from MS-VBA:** where a `Variant` holds an object whose default member returns a `Variant` holding the `Integer` 32767,
`v + 1` is the `Long` 32768. In MS-VBA it is the `Integer` 32767, with no error: the addition is lost. With the same object, an `Object`
variable or a variable of the class gives 32768 in both.

A `LongLong` result that overflows, with an operand declared `Variant`, is what MS-VBA 64-bit gives (observed in Excel,
64-bit). A `LongLong` operation of typed operands that overflows is 6.

**RD-VBA differs from MS-VBAL:** MS-VBAL §5.6.9.3 raises 6 for a `LongLong` overflow with an operand declared `Variant` too.

|Operation|Result|
|---|---|
|`+`, binary `-`|The `Double` of the operation: `CVar(9223372036854775807^) + 1` is the `Double` `9.22337203685478E+18`.|
|`*`, where the product as a `Double` (rounded to nearest) is within -2^63 and 2^63|The `LongLong` the product wraps around to: `CVar(4611686018427387904^) * 2` (2^62 times 2) is the `LongLong` `-9223372036854775808`.|
|`*`, any other product|The `Double` of the product.|

For an infinity and a NaN, MS-VBA's `Variant` arithmetic differs from typed arithmetic, and RD-VBA follows it:

|`Variant` operation|Typed operation|
|---|---|
|A `Single` result that is not finite is a `Double`, with no error: a `Variant` holding a `Single` infinity, plus one, is a `Double` infinity.|A `Single` result of finite operands that is not finite is 6.|
|A `Double` result that is not finite is 6, an infinity's or a NaN's included, and assigns nothing.|A `Double` of an infinity is IEEE-754's, with no error: infinity plus one is infinity.|

An infinity and a NaN are values of `Single`, `Double` and `Variant`: they are copied between them, and assigned,
with no error. Converted to any other type, compared (a NaN), or given a sign by `Sgn` (a NaN), they are 6.

Run-time error 6 is `VBRuntimeErrorId.Overflow`. For division
by zero, see [**RD-VBAL §5.6.9.3.6** \ Operator and Mod Operator](#56936--operator-and-mod-operator).

## Static Semantics

The declared type of an arithmetic expression is its effective type, as **MS-VBAL §5.6.9.3** and the sections below give it for the declared types of the operands.

|Operand|Declared type of the expression|
|---|---|
|One is declared `Variant`|`Variant`|
|One is declared `Object`, none `Variant`|Not known before the code runs.|
|An array or a user-defined type, whatever the other operand|Compile error [`VBC09310`](../diagnostics/vbc09310.md) Type mismatch|

## 5.6.9.3.1 Unary - Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3.1** Unary - Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/181ac001-7156-4fed-a518-fb90b828ec59).

|Operand's value type|Effective type|
|---|---|
|`Byte`, `Boolean`, `Integer`, `Empty`|`Integer`|
|`String`|`Double`|
|`Null`|`Null`: the result is `Null`.|
|Any other numeric type, or `Date`|The operand's type|

Negating the least value of a declared `Integer`, `Long` or `LongLong` overflows (6): `i = -i` for an `Integer` of -32768 raises the error and leaves `i` unchanged. A `Variant` operand's result is widened instead ([Runtime Semantics](#runtime-semantics)).

## 5.6.9.3.2 + Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3.2** + Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/91621d4b-3da3-4fe9-9581-adda857efe05).

Two `String` operands are concatenated, and so are a `String` and `Empty`, in either order: `Empty + "5"` is the `String` `5`.
RD-VBA follows MS-VBA here (observed in Excel), where MS-VBAL adds a `String` and `Empty` as `Double` values.

MS-VBAL's grammar has no unary `+`. The VBE removes one from the code, whether it is typed or imported, and RD-VBA reads
and erases it the same way, as a language core extension ([**RD-VBAL §1.1.2** Language Core Extensions](rd-vbal.1.1.2.language-core-extensions.md)).
A program runs as the code the VBE keeps:

|Written|Kept by the VBE|Value|
|---|---|---|
|`x = +1`, `x = ++1`|`x = 1`|1, an Integer|
|`x = -+1`, `x = +-1`|`x = -1`|-1, an Integer|
|`x = +"1"`|`x = "1"`|"1", a String|
|`x = +True`|`x = True`|True, a Boolean|
|`Foo +1`|`Foo 1`|1, an Integer|

So a unary `+` is no operator, and converts nothing. A variable after it is still the variable: `Foo +x` passes `x` by
reference, and `Set o = +obj` assigns the object. No node of the syntax tree stands for a `+`. Each one is kept as
the module's trivia, as a comment is ([ErasedPlusTriviaNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Abstract.ErasedPlusTriviaNode.html)), so that the source can be written back as it was read.

A `For` loop's `ForNext` instruction adds `step` to the counter through the addition operator,
`RDCore.Runtime.Semantics.Operators.Arithmetic.BinaryAdditionOperatorRuntimeSemantics`. The step addition is therefore
an overflow-checked operation, not a plain CLR addition
([**RD-VBAL §5.4.2.3** For Statement](rd-vbal.5.4.2.3.for-statement.md)).

## 5.6.9.3.3 Binary - Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3.3** Binary - Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/c966fa50-f49f-44ab-a8f8-f2691fffe048).

The effective type is that of **MS-VBAL §5.6.9.3**, except that the difference of two `Date` values is a `Double`, the number of days between them. A `Date` minus a number is a `Date`.

A `Date` result past the range of a `Date` is an overflow (6) with typed operands, and a `Double` with an operand declared `Variant`.

## 5.6.9.3.4 * Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3.4** * Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/917bed61-f19f-4e7d-9f93-2e44d4ec7432).

The effective type is that of **MS-VBAL §5.6.9.3**, except:

|Operands|Effective type|
|---|---|
|A `Decimal` with a number, a `Boolean`, a `String`, a `Date` or `Empty`|`Decimal` ([`Decimal` operands](#decimal-operands))|
|A `Currency` with a `Single`, a `Double` or a `String`|`Double`|
|A `Date` with a number other than a `Decimal`, a `Boolean`, a `String`, a `Date` or `Empty`|`Double`|

## 5.6.9.3.5 / Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3.5** / Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/8628f21c-3f02-42b1-908c-201bd7ffe1b5).

|Operands|Effective type|
|---|---|
|Two integral, `Boolean` or `Empty` operands|`Double`|
|A `Decimal` with a number, a `Boolean`, a `String`, a `Date` or `Empty`|`Decimal` ([`Decimal` operands](#decimal-operands))|
|A `Double`, `String`, `Currency` or `Date` with an operand that is not a `Decimal` or `Null`|`Double`|
|A `Single` with a `Byte`, `Boolean`, `Integer`, `Single` or `Empty`|`Single`|
|A `Single` with a `Long` or `LongLong`|`Double`|

Division by zero with no `Decimal` operand (for one, see [`Decimal` operands](#decimal-operands)):

|Operands|Error|The `Single` or `Double` variable a `Let` assigns|
|---|---|---|
|Declared types, a non-zero number divided by zero|11 (Division by zero)|Gets the infinity.|
|Declared types, zero divided by zero|6 (Overflow)|Gets the NaN.|
|An operand declared `Variant`, a non-zero number divided by zero|11|Is unchanged.|

## 5.6.9.3.6 \ Operator and Mod Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3.6** \ Operator and Mod Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/09fdf266-a9d5-4ecb-b7d8-ffd1361cb349).

### Static Semantics

`\` and `Mod` share their rules. The effective type is:

|Operands|Effective type|
|---|---|
|A `Byte` with `Empty`|`Integer`|
|A floating-point, fixed-point, `String` or `Date` operand, with one that is not a `LongLong` or `Null`|`Long`|
|A `LongLong` with a number, `Boolean`, `String`, `Date` or `Empty`|`LongLong`|
|Any other pair|As **MS-VBAL §5.6.9.3** gives it.|

### Runtime Semantics

|Condition|Run-time error|
|---|---|
|An integral division or `Mod` by zero.|11 (Division by zero)|

Run-time error 11 is `VBRuntimeErrorId.DivisionByZero`.

## 5.6.9.3.7 ^ Operator

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.3.7** ^ Operator](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/c3f526af-9d58-47f9-a6be-22ab81e8747a).

The `^` operator is the sole exception to computation in the effective type
([**RD-VBAL §5.6.9.2** Simple Data Operators](rd-vbal.5.6.9.2.simple-data-operators.md#computation-in-the-effective-type)):
its effective type is always `Double`. The `^` operator is evaluated as IEEE-754 exponentiation, except where that
gives no finite number:

|Condition|Run-time error|
|---|---|
|`0` to a negative power.|5 (Invalid procedure call or argument)|
|A negative number to a fractional power (`(-8) ^ (1 / 3)`), which has no real result.|5 (Invalid procedure call or argument)|
|A result past the range of a `Double` (`10 ^ 400`).|6 (Overflow)|

A `Variant` operand doesn't change this: `Double` has nothing wider. `0 ^ 0` is `1`.
