# 5.6.6 Parenthesized Expressions

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.6** Parenthesized Expressions](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/8c1b7427-670d-45e2-bc4b-39ab84ba5b20).

A parenthesized expression is one syntax for two operators, the way `=` is an assignment or a comparison and `!` a
type hint or a dictionary access. Which one a pair of parentheses is depends on where it is written:

|Where|Operator|What it does|
|---|---|---|
|Around an operand of an operator: `(a + b) * c`, `-(a + b)`, `Not (x Or y)`, `(o) Is Nothing`; around what is already in parentheses|`"__p()_op"`, the _precedence operator_|Groups the operand, as MS-VBAL §5.6.6 has it.|
|Anywhere else: an argument (`Foo (x)`, `Foo a, (b)`, `Call Foo((x))`), the value of an assignment (`x = (y)`, `Set x = (o)`), a condition (`If (x) Then`)|`"__c()_op"`, the _explicit let-coercion operator_, an RD-VBA addition|Forces a _let-coercion_ frame: an argument written in parentheses is passed by value whatever its parameter is (a `Declare`'s `String` is the exception below).|

Either way, the parenthesized expression's declared type is the enclosed expression's, and it "evaluates to the simple
data value of its enclosed expression" (MS-VBAL §5.6.6) - a value bound to nothing. A `Variant`'s is still a `Variant`'s
value, which `(v + 1) = "2.0"` compares as text ([**RD-VBAL §5.6.9.5**](rd-vbal.5.6.9.5.relational-operators.md#an-expression-over-a-variant)). For an object, whether an
object variable or a `Variant` holds it, that is what its default member returns, read **once** for each pair of
parentheses (recorded in Excel), except for [a `Variant` given to a call](#a-variant-given-to-a-call):

|Expression, `o`'s default member returning `p`|Is|
|---|---|
|`(o) Is Nothing`, `(o) Is o`|`p Is Nothing`, `p Is o` - a trap: the parentheses do not group `o`, they read it|
|`TypeName((o))`, `Set x = (o)`|`TypeName(p)`, `Set x = p`|
|`((o))`|`p`'s default member in turn - `Argument not optional` when `p` is a `Collection`, whose `Item` takes the key|

A `Variant` that holds `Empty`, `Null` or an `Error` value evaluates to the value it holds: `Foo (v)` passes it as it is.

An array in parentheses, whether an array variable or a `Variant` holds it, is a copy of the array, of the same element type
(MS-VBAL §5.5.1.2.7).

An object with no default member has no simple data value, which raises error 438 when the parentheses are evaluated
(MS-VBAL §5.6.2.2, as MS-VBA has it), and `Nothing` raises error 91. `TypeOf` tests an object as it is written:
`TypeOf (o) Is T` is a syntax error.

**RD-VBA differs from MS-VBAL:** a `String` variable in parentheses, given to the `ByVal String` parameter of a `Declare`, takes what the function
writes, as it does without them. MS-VBAL has it a value, which nothing writes to; **MS-VBA** gives it back (observed in Excel). See
[**RD-VBAL §5.2.3.5** External Procedure Declaration](rd-vbal.5.2.3.module-declarations.md#5235-external-procedure-declaration).

But for that and for [the object a `Variant` gives a call](#a-variant-given-to-a-call), neither operator deviates from
MS-VBAL: the precedence operator is what it specifies, and the explicit let-coercion operator makes structural what it
leaves implicit: what parentheses do to an argument, a classic trap. See
[**RD-VBAL §3.3.1** Unary Operators](rd-vbal.3.3.1.unary-operators.md) and
[**RD-VBAL §5.5.1** Let-coercion](rd-vbal.5.5.1.let-coercion.md).

## A `Variant` given to a call

An object in parentheses is not always read when a call is given it. An expression declared `Object` or as a class is read
wherever it is given. An expression declared `Variant` can give the object it holds, `Nothing` included. How the call is bound
decides.

This deviates from MS-VBAL §5.6.6, which has no exception for a call.

### Bound early

A `Sub` or a `Function`, a class's member and a library's member have one rule for a parameter declared `Variant` (recorded in
Excel):

|What is in the parentheses|A `ByVal` parameter|A `ByRef` parameter|
|---|---|---|
|A `Variant` variable: `P (v)`|The object `v` holds|What its default member returns: error 438 when it has none, error 91 for `Nothing`|
|What a call declared `Variant` returns: `P (MadeV())`, `P (d("a"))` with `d` an `Object`|The object|The object|
|An `Object`, or an object of a class: `P (ob)`, `P (MadeObject())`|What its default member returns|What its default member returns|

An element of an array, a field of a record and a function's own name in its body are treated as a variable is, and a public
variable of an object as a call. `(v("a"))`, with `v` a `Variant` that holds an object, is treated as an element of an array is, like
`(v(0))`: this is not measured in Excel. The index of a property that is assigned (`t.P((v)) = 1`) is an argument like another.

A library's parameter is `ByRef` when its type library declares it so, as the `VBA` library does for its `Variant` parameters
([**RD-VBAL §5.6.13**](rd-vbal.5.6.13.index-expressions.md)). `k.Add (v)`, with `k` a `Collection`, adds what the default member
returns, and `k.Add (d("a"))` adds the object.

The parameters of an event are given the arguments of a `RaiseEvent` by the same rule ([**RD-VBAL §5.4.2.20**](rd-vbal.5.4.2.20.raiseevent-statement.md)).
The error of an argument is the statement's, and no handler runs.

A `ParamArray` is given what a `ByRef` parameter is. Excel has recorded it for what a call returns, `PA (MadeV())`, and not for a
variable.

A parameter of another type and a parameter of a `Declare` are given what the default member returns.

### Bound late

An argument of a member called by name through an `Object` or a `Variant`, and the value assigned to a property reached by
name through one, are given the same way whatever the parameter is. The declared type of the expression in the parentheses
decides (recorded in Excel):

|`o` is an `Object`|What the member is given|
|---|---|
|`o.M (v)`, `x = o.F((v))`, `o.P = (v)`, `Set o.P = (v)`, `v` a `Variant`|The object `v` holds, `Nothing` included. Its default member is not read, however many pairs of parentheses there are.|
|`o.M (ob)`, `ob` an `Object` or of a class|What the default member of `ob` returns: error 438 when it has none, error 91 for `Nothing`.|

Any expression declared `Variant` is given this way: an element of an array, a public variable of an object, what a function
returns. The member is still given a value, so what it assigns to a `ByRef` parameter does not reach `v`. `CallByName` is a
function of the standard library, called early: its `ParamArray` is given the arguments as [any `ParamArray`](#bound-early) is.

The index of a default member that is assigned depends on how the statement names what is indexed. None of these is measured
in Excel.

|Statement|How the index is given|
|---|---|
|`o((v)) = 1`, `o` an `Object`|As an argument of a call bound late|
|`Module1.o((v)) = 1`, the same `o` named through its module|As to [a call bound early](#bound-early)|
|`v((w)) = F()`, `v` and `w` each a `Variant`|What the default member of `w` returns|

A class module's member can take the object into a parameter declared as a type other than `Variant`, `Object` or a class, such
as a `Long`. The object is read there: once, or a type mismatch (error 13) when it has no default member.
