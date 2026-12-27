# 5.5.1.1 Static semantics

This section corresponds to [**MS-VBAL §5.5.1.1** Static semantics](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/4ef84713-33da-445b-942e-345982b3267d).

The pairs of declared types MS-VBAL §5.5.1.1 makes invalid to Let-coerce are checked by
`LetCoercionStaticSemantics`, and reported as
[`VBC09310`](../diagnostics/vbc09310.md) (Type mismatch), except for a record given to a `Variant`:

- A user-defined type of the project, or an array of one, Let-coerced to `Variant` is [`VBC09382`](../diagnostics/vbc09382.md) (Only user-defined types defined in public object modules can be coerced to or from a variant or passed to late-bound functions), as MS-VBA reports it (observed in Excel).
- A user-defined type from an external reference may be Let-coerced to `Variant`.

## An object where a value is expected

Where a value is expected, an object stands for its _simple data value_: what its default member returns
(**MS-VBAL §5.5.1.2.13**). `ObjectValueStaticSemantics`
checks at compile time that it can have one, as MS-VBA does (recorded in Excel, each statement compiled alone):

|The object|Where a value of a declared type is expected|`Abs`, `Int`, `Fix`|`Len`, `LenB`|Where a `Variant` is expected|
|---|---|---|---|---|
|The `Nothing` literal|[`VBC09304`](../diagnostics/vbc09304.md) Invalid use of object|`VBC09304`|`VBC09304`|compiles|
|Of a class whose default member takes an argument (a `Collection`)|[`VBC09339`](../diagnostics/vbc09339.md) Argument not optional|`VBC09339`|`VBC09339`|compiles|
|Of a class whose default member returns an object|[`VBC09310`](../diagnostics/vbc09310.md) Type mismatch|compiles|[`VBC09333`](../diagnostics/vbc09333.md) Variable required|compiles|
|Of a class whose default member returns a `String` or a `Variant`|compiles|compiles|compiles|compiles|
|Of a class whose default member returns another value|compiles|compiles|`VBC09333` Variable required|compiles|
|Of a class that has no default member|compiles; run-time error 438 when it runs, [`RDC11015`](../diagnostics/rdc11015.md)|compiles|compiles|compiles; assigned to a `Variant` with `Let`, run-time error 438, `RDC11015`|

A value of a declared type is expected:

- of the value of a `Let` assignment to a variable of a value type (a number, a `String`, a `Boolean`, a `Date`, an
  enumeration);
- of an argument of a parameter declared with a value type, `ByVal`, or `ByRef` and given an expression;
- of an operand of any operator but `Is`: arithmetic, `&`, the comparisons, `Like`, the logical operators;
- of an argument of a function of the standard library whose parameter MS-VBA types, although MS-VBAL declares it
  `Variant`: the conversions `CBool` to `CVErr` (not `CVar`, `CVDate` or `CDec`), `Sgn`, and the `$` functions of the
  `Strings` module (`Left$`, `Mid$`, `Trim$`, …).

`Abs`, `Int` and `Fix` expect a value of any type. `Len` and `LenB` expect "any valid string expression, or any valid
variable name" ([**RD-VBAL §6.1.2.11.1.22**](rd-vbal.6.1.2.11.strings.md#61211122-len--lenb)): an object's value is no
variable, so it must be a `String` or a `Variant`. Every other parameter declared `Variant` takes an object
as it is: `CVar`, `Round`, `Hex`, `Str`, `Left`, `Mid`, `Trim`, the functions of `DateTime` and `Information`, `IIf`,
`Choose`. A standard-library parameter says which it is with
`StdLibValueAttribute`.

MS-VBAL §5.5.1.1 makes an object of a class that has no accessible default member statically invalid to Let-coerce.
MS-VBA compiles it, and raises run-time error 438 (Object doesn't support this property or method) when it runs, or 91
(Object variable or With block variable not set) when the variable holds `Nothing` (recorded in Excel:
`c = o`, `c = CInt(o)`, `Split("a,b,c", ",", o)`). RD-VBA does what MS-VBA does: the object is read for a value when it
runs, as a late-bound one is. Where a value of a declared type is expected, or a `Variant` is `Let`-assigned the object,
the static pass states that its value is Let-coerced (`ExpressionFact.IsLetCoerced`), and RDCore.Diagnostics
reports [`RDC11015`](../diagnostics/rdc11015.md), a warning that stands in for the compile error the specification
makes it. A parameter declared `Variant`, and `Abs`, `Int`, `Fix`, `Len` and `LenB`, take the object as it is: the
coercion there is the run time's, and nothing is reported. And the specification asks only for an "accessible default
Property Get or function", where MS-VBA also asks that it take no argument, which RD-VBA does too.

## A `LongLong`

MS-VBAL §5.5.1.1 makes it invalid to implicitly Let-coerce a `LongLong` to any declared type other than `LongLong` or
`Variant`. MS-VBA refuses only what is narrower than it, and RD-VBA does what MS-VBA does (recorded in Excel, 64-bit):

|To|Implicitly|
|---|---|
|`Byte`, `Integer`, `Long`, an enumeration, `Currency`|[`VBC09310`](../diagnostics/vbc09310.md) Type mismatch|
|`Single`, `Double`, `String`, a fixed-length `String`, `Boolean`, `Date`, `LongPtr`, `Variant`|compiles|

A `LongPtr` is a `LongLong` in a 64-bit environment and a `Long` in a 32-bit one ([**RD-VBAL §2.4.1**](rd-vbal.2.4.1.intrinsic-types.md)),
and so is the address an `AddressOf` expression gives: `ByVal lpfn As Long` takes one in a 32-bit environment, and refuses
it in a 64-bit one. The rule holds wherever a value is Let-coerced: an assignment, and an argument given to a parameter of
a value type.

## A value written out that never converts

RD-VBA refuses, at compile time, a value written out that no run could give its target. MS-VBA compiles each of these and raises the error every time the statement runs; under `On Error Resume Next` it skips the statement and goes on. In RD-VBA the project has to correct it.

|Written|Given to|Reported|MS-VBA, at run time|
|---|---|---|---|
|A `String` literal with no digit and no `&`, the empty one included|a number, an enumeration, a `Date`|[`VBC09310`](../diagnostics/vbc09310.md) Type mismatch|13|
|A call of the standard library's `CVErr`|a number, an enumeration, a `Date`, a `Boolean`, a `String`|`VBC09310` Type mismatch|13|
|The `Null` literal|a number, an enumeration, a `Date`, a `Boolean`, a `String`, a fixed-length `String`|[`VBC09393`](../diagnostics/vbc09393.md) Invalid use of Null|94|

It applies where the static pass Let-coerces the value: an assignment (to a variable, an element, a field, a property, the result of a function, or a default `Property Let`), an argument given to a typed parameter, of a library's procedure too, the arguments of `RaiseEvent`, the start, length and value of the `Mid` statement, the path and record length of `Open`, and the two paths of `Name`.

Only the value as written is refused. In parentheses, concatenated, or named by a constant or a variable, it compiles and raises its error when it runs. A text that some regional setting converts (`"1,5"`, `"$5"`, a date) is never refused, and neither is any text given to a `Boolean`, whose words for `True` and `False` differ with the language of Windows. A constant declared with such a value is refused too, as MS-VBA refuses it.

## The `Empty` and `Null` literals

**MS-VBAL §3.3.5.2** gives the `Empty` and `Null` literals a declared type of `Variant`, and a `Variant` is valid to
Let-coerce to an array. So `a = Empty`, with `a` declared `As Integer()`, compiles, and so do `a = Null` and `F = Empty` in
a function declared `As Integer()`; the value each holds is no array, and the assignment raises run-time error 13 (Type
mismatch) when it runs. This is what MS-VBA does (recorded in Excel). RDCore.Diagnostics reports
[`RDC11016`](../diagnostics/rdc11016.md) from the declared types of the target and the value: the assignment fails whenever it runs.
