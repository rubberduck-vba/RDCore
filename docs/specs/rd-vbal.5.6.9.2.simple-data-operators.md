# 5.6.9.2 Simple Data Operators

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.6.9.2** Simple Data Operators](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/dccbdeae-5b2e-4c2e-857e-1ad9b861e196).

## Runtime Semantics

A simple data operator - every operator but `Is` - "first evaluates its operands as simple data values": an operand that
is an object, or a `Variant` that holds one, is what its default member returns (**MS-VBAL §5.6.2.2**), before anything
else. `o + 1.5` of an object whose default member returns `42` is `43.5`, as in MS-VBA. An operand that has no value is
the operation's error: `Nothing` is `91`, an object with no default member `438`, one whose default member takes an
argument `450`. An operand an analysis assumes is not read.

When a default member returns a `Collection`, which has no value, the error depends on the operator and on how the operand is
declared.

|The operand is declared|A comparison, `Like`, `&`|An arithmetic or logical operator, a sign|
|---|---|---|
|As a class whose default member returns a `Variant`, or as `Object`|`450`|`438`|
|`Variant`|`13`|`13`|

These are MS-VBA's numbers, and RD-VBA follows MS-VBA. **MS-VBAL §5.6.2.3** allows only a compile error, or run-time error
`9` or `13`.

The condition of an `If` or a loop raises `13`, and so does the selector of a `Select Case`. An operand of a class whose
default member is declared to return an object is a compile error
([**RD-VBAL §5.5.1.1** Static semantics](rd-vbal.5.5.1.1.static-semantics.md#an-object-where-a-value-is-expected)).

The value keeps its kind, on which the operation depends. MS-VBA decides it by how the object is reached (observed in Excel):

|The object is reached through|The default member returns|The operand is|
|---|---|---|
|An expression declared as its class|`Variant`|A `Variant`|
|An expression declared as its class|Any other declared type|A value of that type|
|An expression declared `Object` or `Variant`|Any type|A `Variant`|

So `o = "Total"` is `False`, and not a type mismatch, when the default member returns a `Variant` holding `5`. `h + 1` overflows for a class
variable `h` whose default member is declared `As Integer` and returns `32767`; the same object in an `Object` variable gives the `Long` `32768`.

**RD-VBA differs from MS-VBA** when the default member returns an object that has a default member of its own, in a `Variant` or as `Object`: Excel
loses the operation, and RD-VBA evaluates it on purpose. With `h` a class variable whose value is reached that way and is `5` (observed in Excel, 64-bit):

|Expression|Excel|RD-VBA|
|---|---|---|
|`h + 1`|`5`|`6`|
|`h & "x"`|`5`|`5x`|

With the same object in a `Variant` `v`, Excel raises error 13 for `v + 1` and `-v`; RD-VBA gives `6` and `-5`.

The _evaluation pipeline_ of all operators then follows a fixed sequence of three steps:

1. **Effective type.** The _effective type_ of the operation is determined, based on the _declared type_ of its
   _operands_.
2. **Validation.** All non-null operands (every operand that is not a
   [VBNullValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBNullValue.html)) are let-coerced to the determined
   effective type of the operation ([**RD-VBAL §5.5.1.2** Runtime semantics](rd-vbal.5.5.1.2.runtime-semantics.md)).
3. **Evaluation.** A templated method evaluates a result from the validated operands.

The sequence may be aborted at any point to return an _error result_. An error result encapsulates
[VBRuntimeErrorInfo](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Errors.VBRuntimeErrorInfo.html) error metadata.

### Operand validation

The arithmetic, relational and concatenation (`&`) operators validate their operands through
`OperatorRuntimeSemantics.LetCoerceNonNullOperand`.

`LetCoerceNonNullOperand` has a `TypeInfo`-equality short-circuit: an operand whose `TypeInfo` equals the destination
type is not coerced. The short-circuit does not apply to a
[VBVariantValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBVariantValue.html) operand: a `Variant` operand is always
let-coerced, even when its `TypeInfo` equals the destination type.

A `VBVariantValue`'s `TypeInfo` mirrors its wrapped value's; see
[**RD-VBAL §5.5.1.2.12** Let-coercion to Variant](rd-vbal.5.5.1.2.runtime-semantics.md#551212-let-coercion-to-variant).

## When an operand is read

**MS-VBAL §5.6.9.2** says an operator evaluates its operands. It does not say in which order, nor when an operand that is
a variable takes its value if a call in the same expression changes that variable. RD-VBA does what MS-VBA does. The order
shows when the right operand makes a call or creates an object with `New`, and when the left operand of a comparison that is
made the other way round does.

Some calls are made ahead of the whole expression ([below](#the-calls-made-ahead)). For the rest, the type the operands are
converted to, and what the left operand is, decide:

|Operation|The left operand|
|---|---|
|Of `Single` or `Double` operands, which every `/`, every `^` and any operation of a `Date` are|Evaluated after the calls of the right operand, which are made ahead|
|Of `String` operands, when the left one is a `String` in a place|Read after the right operand|
|Of a `Variant` operand, when the left one is a `Variant` in a place|Read after the right operand|
|Of a `Variant` operand, when the left one is a `String` in a place and the operator is not a logical one|Read after the right operand|
|A comparison of a `Byte`, `Integer`, `Long`, `Single` or `Double` with a `Currency` on its right|Evaluated after the right operand: the comparison is made the other way round|
|Any other|Evaluated after the calls made ahead and before the rest of the right operand, and its value kept|

A *place* is a variable, a field of a record or an element of an array, in parentheses or not. These are not places: a
member of an object (`o.Name`), what a call or an operation gives, a fixed-length `String`, and an element of an array that
a `Variant` holds. So `r.V + Change(r.V)` reads the `Variant` field `V` of the record `r` after the call, and
`o.V + Change(o.V)` reads the member `V` of the object `o` before it.

The index of a `String` or `Variant` element is evaluated after the calls made ahead and before the rest of the right operand,
and the element is read after it.

In these statements, `a` is `4`, and `B` adds 1 to the variable it is given by reference and returns the new value:

|Statement|Type of `a` and `B`|`x`|
|---|---|---|
|`x = a - B(a)`|`Integer`, `Long`, `LongLong`, `Currency`|`-1`|
|`x = a - B(a)`|`Single`, `Double`, `Date`, `Variant`|`0`|
|`x = a / B(a)`|`Long`|`1`|
|`x = a * 2 - B(a)`|`Long`, `Variant`|`3`|
|`x = a * 2 - B(a)`|`Double`|`5`|
|`x = B(a) + a + B(a)`|`Long`, `Variant`|`16`|
|`x = B(a) + a + B(a)`|`Double`|`17`|
|`x = B(a) - Sqr(a)`|`Long`, `Double`|`3`|

In `<`, `<=`, `>`, `>=`, `=` and `<>`, the `Currency` on the right is evaluated first, whole: `F() < G()` is made as
`G() > F()`. Neither operand waits for the calls in the other. With a `LongLong` or a `Currency` on the left, a comparison is
as any other operation. `+`, `-` and `*` are never made the other way round.

In these, `n` is a variable of the type given, which holds `4`, and `C` adds 1 to it and returns the new value as a `Currency`:

|Expression|Type of `n`|Value|
|---|---|---|
|`n + C(n)`|`Long`, `LongLong`, `Single`, `Double`|`9`|
|`n * C(n)`|`Long`, `LongLong`|`20`|
|`n * C(n)`|`Single`, `Double`|`25`|
|`n < C(n)`|`Long`, `Single`, `Double`|`False`|
|`n < C(n)`|`LongLong`, `Currency`|`True`|

### The calls made ahead

A call that a value waits for is made ahead of everything else in the expression, whatever the operations around it are. A value
waits for a call in three places:

- The left operand of an operation of `Single` or `Double` operands waits for each call in the right operand.
- The left operand of an operation that is a `Single`, a `Double` or a `Date` beside a `Variant` waits for the calls in the arguments of
  a member of an object (`d * Items(Next1())` of a `Collection`), of `CDec`, and of a library function whose last argument is left
  out (`d * Round(Next1())`). It doesn't wait for the member or the function itself, nor for a call in the argument of a
  procedure that returns a `Variant`.
- The last argument of a call waits for each call in the arguments before it
  ([**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)).
  In a call of a member of an object declared as its class, with more than one argument, the object waits for the calls in all of them.

Nothing waits for a function whose returned array is indexed at once, as `Values()(1)` does: it is called in its place.

Those calls are made in the order they are written. Only the calls are: the operations around them are computed in their place,
with what the variables hold by then. A call in the argument of a call made ahead is part of it: in
`1.5 * (n + Add(H(), 1))`, `H` is called once, for `Add`.

With `F`, `G`, `H` and `K` that return a `Double`:

|Expression|The functions are called in this order|
|---|---|
|`F() - G()`|`G`, `F`|
|`F() + G() + H()`|`G`, `H`, `F`|
|`F() * G() + H() * K()`|`G`, `H`, `K`, `F`|
|`Sqr(2 * Log(F())) * Cos(6.28 * G())`|`F`, `G`|

In the last one, `2` waits for `Log`, so that no function is left in its place.

With `G`, `H` and `K` that return a `Long`, and `F` a `Double`:

|Expression|The functions are called in this order|
|---|---|
|`G() - H()`|`G`, `H`|
|`F() * (G() - H())`|`G`, `H`, `F`|
|`G() + CLng(1.5 * H())`|`H`, `G`|
|`G() + CLng(F() * H())`|`H`, `G`, `F`|
|`G() + Add(H(), K())`|`H`, `G`, `K`, `Add`|

And with a `Long` `n` that is `4`, which `B` adds 1 to:

|Expression|Value|Read after the call|
|---|---|---|
|`n - B(n)`|`-1`|No: nothing waits for `B`|
|`1.5 * (n - B(n))`|`0`|Yes: `1.5` waits for `B`|
|`(n - B(n)) * 1.5`|`-1.5`|No|
|`n - CLng(1.5 * B(n))`|`-3`|Yes: `1.5` waits for `B`|

> [!NOTE]
> **Not implemented.** MS-VBA's order is not followed in these:
>
> - In `A(G()) = CLng(1.5 * H())` and `A(G(), CLng(1.5 * H()))`, MS-VBA calls `H` first, and RD-VBA `G`.
> - In `F() * Items(H()) * Items(K())`, of a `Collection`, MS-VBA calls `H`, `K`, `F`, and RD-VBA `H`, `F`, `K`.
> - In `n + Round(D())` and `n + CDec(D())`, of a `Long` `n` and a `Double` `D()`, MS-VBA reads `n` after the call, and RD-VBA before it.
> - In `n + Len(Mid$(s, F()))`, where the last argument of `Mid$` is left out, MS-VBA reads `n` after the call, and RD-VBA before it.

> [!NOTE]
> **Deliberate difference.** When a call changes a `String` that is the left operand, MS-VBA may read the memory the old
> text was in, which the text the call returns can have taken: `s & Change(s)` can give the returned text twice. RD-VBA
> reads the variable, as it is after the call.

## Computation in the effective type

The evaluation step (step 3) computes an operator's result in the operation's effective type, in that type's own
representation, and never through a `Double` intermediate.

|Effective type|Computed in|
|---|---|
|`Long`|The `Long` representation, a 32-bit `int`.|
|`Currency`, `Decimal`|`decimal`|
|`Single`|`float`|

See [**RD-VBAL §5.6.9.3** Arithmetic Operators](rd-vbal.5.6.9.3.arithmetic-operators.md) for checked arithmetic and
the `^` operator, [**RD-VBAL §5.6.9.5** Relational Operators](rd-vbal.5.6.9.5.relational-operators.md) for
comparisons, and [**RD-VBAL §5.6.9.8** Logical Operators](rd-vbal.5.6.9.8.logical-operators.md) for bitwise
computation.

## Implementation

- The node parameter of `OperatorRuntimeSemantics<TContext,TFlags>` is typed
  [ExpressionNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Abstract.ExpressionNode.html).
- Nothing in the operator runtime-semantics hierarchy reads `.Left`, `.Right` or `.Token` off the node parameter.
  It reads the node's identity (`.Identity`) and its source location, to attribute the operation and its errors to
  the node. Beyond those, it only tests the node's type: to flag which operand position (unary, binary left or binary
  right) an operand holds in the semantic analysis, and to name the node type in an internal-error message.
- Only the token-dispatch layer, `OperatorRuntimeSemanticsProvider`, reads `.Token` off the operator node.

The operator strategies do not require a binary or unary operator node
([VBBinaryOperatorExpressionNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Expressions.VBBinaryOperatorExpressionNode.html),
[VBUnaryOperatorExpressionNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Expressions.VBUnaryOperatorExpressionNode.html)) as their
node parameter. Requiring one would force the fabrication of synthetic nodes, which RD-VBA rules out, as it does for
let-coercion ([**RD-VBAL §5.5.1.2** Runtime semantics](rd-vbal.5.5.1.2.runtime-semantics.md)).

See [**RD-VBAL §5.4.2.10** Select Case Statement](rd-vbal.5.4.2.10.select-case-statement.md) for a caller that
invokes the operator strategies directly, with its own expression node.
