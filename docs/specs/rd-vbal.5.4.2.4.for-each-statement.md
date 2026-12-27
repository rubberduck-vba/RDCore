# 5.4.2.4 For Each Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.2.4** For Each Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/b132463a-fd25-4143-8fc7-a443930e0651).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[ForEachStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.ForEachStatementNode.html)|`ForEachOpener`|The `For Each` opener. Its `End` is the offset right past the `Next` closer.|
|None (synthesized)|`ForEachNext`|The `Next` closer; `Node` is `null`. Its `Target` is the body's first instruction; its `Matching` is the offset of its `ForEachOpener`.|

The resolved targets have the same shape as a `For` loop's
([**RD-VBAL §5.4.2.3** For Statement](rd-vbal.5.4.2.3.for-statement.md);
[**RD-VBAL §3.5.2** Instruction](rd-vbal.3.5.2.instruction.md)).

## Static Semantics

MS-VBAL requires the `For Each` collection to be an array or an enumeration-capable object reference. What **MS-VBA**
refuses, RD-VBA refuses the same way (recorded in Excel):

|The collection is|Example|Error|
|---|---|---|
|No name, member or call: a literal, an operator's result, anything in parentheses|`For Each v In 5`, `For Each v In "abc"`, `For Each v In (a)`|[VBC00001](../diagnostics/vbc00001.md) _Syntax error_|
|A value of an intrinsic type, or a record|`For Each v In n`, of a `Long`; `For Each v In LongFn()`; `For Each v In q`, of a `Type`|[VBC09379](../diagnostics/vbc09379.md) _For Each may only iterate over a collection object or an array_|
|A project, a module or an Enum type|`For Each v In Strings`, `For Each v In Color`|`VBC09379`|

**MS-VBA** also refuses a `WithEvents` variable, written by its name alone, as the control variable
(`For Each Source In c`): [VBC09333](../diagnostics/vbc09333.md) _Variable required_, at the name. Loop with another
variable, and `Set` the `WithEvents` variable from it.

A `Variant` is iterated as what it holds when the loop runs: one that holds no array and no object is run-time error
13, and a `Next` reached after it is run-time error 92 (see [Errors](#errors)).

An object of an enumerable class can be efficiently iterated using
a `For Each...Next` loop. `For Each...Next` enumeration is intended to be used with collections containing objects
([**RD-VBAL §2.4.2.3** Enumerable Class Types](rd-vbal.2.4.2.non-intrinsic-types.md#2423-enumerable-class-types)).

## Runtime Semantics

`For Each` is implemented for arrays and for objects that expose an enumeration member.

A language-level condition in a well-formed program never reports `InternalError`; such a condition raises a
run-time error.

### ForEachOpener

1. Evaluate the collection expression once.
2. When the collection is a `Variant` holding an array, unwrap it: `For Each x In v` enumerates a `Variant` holding an
   array in the same way as a declared array.
3. When the collection is a [VBArrayValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBArrayValue.html):
   1. If the array was never initialized (`VBArrayValue.IsInitialized` is false: a `Dim` with no bounds, never
      `ReDim`'d), raise error 92.
   2. If the array's declared bounds hold zero elements, empty the control variable (see
      [The control variable after the loop](#the-control-variable-after-the-loop)) and skip the body entirely by
      branching to `Instruction.End`, per
      **MS-VBAL §5.4.2.4**'s "if the array has no elements".
   3. Otherwise, assign the first element to the control variable, store a
      [ForEachState](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Shared.ForEachState.html), and fall through into the body. The
      assignment is a Set-assignment when the array's item type is `Object` or a class, or when the element holds an
      object; it is a Let-assignment otherwise. The same rule applies to each later element.
4. When the collection is `Nothing`, raise error 424 (Object required), as MS-VBA does.
5. When the collection is a live object whose class exposes a member with `VB_UserMemId = -4` (commonly `_NewEnum`),
   invoke that member and store a `ForEachState` holding the *enumerator* object it returns (see *Object enumeration*
   below), then ask the enumerator for its first member as an array's first element is taken. When it has none, empty
   the control variable and skip the body. The member's declared type may be `IUnknown`, `Object` or the enumerator's
   own class. When the member returns `Nothing`, raise error 451, as MS-VBA does.
6. When the collection is a live object with no such member, raise error 438.
7. When the collection is anything else (a scalar), raise error 13, `TypeMismatch`.

### ForEachNext

1. Read the `ForEachState` back via `Instruction.Matching`.
2. Advance the index (an array), or ask the enumerator for its next member (an object). When the array or the
   enumerator is exhausted, empty the control variable and fall through past the loop.
3. Otherwise, assign the next element to the control variable, and branch back to the body's first instruction
   (`Instruction.Target`).

A loop is over when it runs out or when `Exit For` leaves it: a jump back into its body runs the body again, and the
`Next` raises error 92. Of a loop that went over an array, the activation keeps a `ForEachState` with neither array nor
enumerator, which `TryGetForEachState` doesn't give out; of one over an object, none. A loop that a `GoTo`, a `GoSub` or an error handler
leaves is not over: back in its body, it goes on with the elements it has left. MS-VBA does both (observed in Excel).

A loop over an object that a jump leaves (`GoTo`, `On...GoTo`, `Exit Do`) keeps its enumerator until the procedure returns or
the loop starts again. The enumerator of a `Collection`, a `Dictionary`, `Forms` or `UserForms` then no longer holds the
members: a member nothing else holds is destroyed and passed over, and destroying a `Collection` or a `Dictionary` ends the
loop. Any other enumerator holds what it did, and so does every enumerator of a loop left by a `GoSub` or an error handler.
When a loop that was left would start again and its header fails because the collection is `Nothing`, the loop stays as it
was, and its `Next` goes on over the collection before, as in MS-VBA (observed in Excel).

**RD-VBA differs from MS-VBAL:** MS-VBAL §5.4.2.4 Set-assigns only when the declared type of the array is `Object`.
MS-VBA also Set-assigns an element that is an object whatever the array is declared as, such as in a `Variant` array,
and so does RD-VBA.

### What the loop holds

- An array is locked while a `For Each` over it runs: a `ReDim` of it is run-time error 10
  ([**RD-VBAL §5.4.3.3** ReDim Statement](rd-vbal.5.4.3.3.redim-statement.md#runtime-semantics)).
- What a collection expression other than a variable's name gives, such as a function's result, is held until the procedure
  returns or the loop starts again, as in MS-VBA (observed in Excel). The objects of an array that a function returned
  outlive the loop.

### Object enumeration

MS-VBAL leaves the enumeration of an object *implementation-defined*. RDCore follows the shape of COM's
`IEnumVARIANT`, reduced to the two members a VBA enumerator is written with:

|Member|Contract|
|---|---|
|`MoveNext() As Boolean`|Advances to the next member; `False` when there is none.|
|`Current As Variant`|The member the enumerator is at.|

The enumerator of a [Collection](rd-vbal.6.1.3.1.collection-object.md) (`IEnumVARIANT`) is a library class that has
them, and so is an enumerator written in VBA: a class whose `_NewEnum` (`VB_UserMemId = -4`) returns `Me`, or any other
object that has the two. Each loop has an enumerator of its own, so loops over the same object, nested or in turn, do
not disturb one another; a member added to a `Collection` while a loop runs is not the loop's.

**RD-VBA differs from MS-VBA:** a loop holds the object it walks until it is over. A `Set` to `Nothing` of the variable
named after `In`, inside the loop (`Set c = Nothing` in `For Each v In c`), leaves the variable as it is while the loop
runs: the loop reaches every member, and the variable still refers to the object after it. MS-VBA lets go of a
`Collection` there, which is destroyed with the members the loop has not reached, and the loop ends.
[RDC11035](../diagnostics/rdc11035.md) warns at such a `Set`.

A member is Set-assigned to the control variable when it is an object and the control variable can hold one, and
Let-assigned otherwise.

`IUnknown` is a library class (`IStdUnknownClass`), the root interface: an object of any class is one in a `Set`
assignment, as it is an `Object`, which is what lets `Property Get NewEnum() As IUnknown` be written as it always has
been. The `VB_UserMemId` of a class module's member travels in the symbol descriptor (`SymbolDescriptor.UserMemId`), so
the host finds the enumeration member and the default member of a workspace class as it does those of the library's.

### The control variable after the loop

**MS-VBAL §5.4.2.4** says that once the loop has finished, the control variable holds the last element of the array or
the collection. **MS-VBA** does not keep it: a loop that runs out empties its control variable, which is then `Empty`, or
`Nothing` for an object variable. Neither MS-VBAL nor the MS Learn page of the `For Each...Next` statement mentions
this. RD-VBA does what MS-VBA does. These are the cases recorded in Excel:

|How the loop ends|The control variable after it|
|---|---|
|The array or the collection runs out, in the procedure itself or in a procedure it calls.|`Empty`, or `Nothing` for an object variable.|
|The array or the collection has no element: `Array()`, `Split("")`, an empty `Collection`.|`Empty`, or `Nothing`.|
|The body assigns the control variable, then the loop runs out.|`Empty`: the assigned value is lost.|
|`Exit For`, a `GoTo` out of the loop, `Exit Sub`, an error handled outside the loop or raised to the caller, even on the last element.|The element the loop was at.|
|A `Next` finds no loop running (error 92), the loop is over and went over an array, and the control variable is a `Variant`.|Left as it was.|
|A `Next` finds no loop running (error 92), the loop never started or went over an object such as a `Collection`, and the control variable is a `Variant`.|`Empty`, unless the collection is declared as an array: then it is left as it was.|
|A `Next` finds no loop running (error 92), and the control variable is an object variable.|Left as it was.|

A `ByRef` parameter used as the control variable empties the caller's variable. The rule is the same for a module
variable, a local and a `Static` local, and for a `Variant` declared `As Variant` or with no type.

[RDC11032](../diagnostics/rdc11032.md) warns where the control variable is read after a loop that can only have run
out ([**RD-VBAL §2.6.4** Rubberduck Core Diagnostics](rd-vbal.2.6.4.rubberduck-core-diagnostics.md)).

### The type of the control variable

`For Each s In c`, with `s` a `String` and `c` a `Collection`, is the compile error
[VBC09392](../diagnostics/vbc09392.md) _For Each control variable must be Variant or Object_, as in MS-VBA, where it
is observed for a `String`, a `Long` and a `Double` over a `Collection`. In RD-VBA a number, a `String`, a `Boolean` or a
`Date` is the error over any object or `Variant`. A variable of a class is an object variable, and is
valid. MS-VBAL asks for a `Variant` only when the collection is declared as an array.

RD-VBA accepts a control variable of an `Enum` type, and one of any type over a collection declared as an array.

### Errors

|Condition|Run-time error|
|---|---|
|The collection is an array that was never initialized (`VBArrayValue.IsInitialized` is false).|92 (For loop not initialized)|
|`ForEachNext` finds no stored `ForEachState` for its `Matching` offset: a `GoTo` landed in the body or on the closer of a loop that never started or is over (it ran out, or `Exit For` left it), or the opener raised an error that was resumed past. A `Variant` control variable is emptied first, unless the collection is declared as an array, or the loop is over and went over an array.|92 (For loop not initialized)|
|The collection is `Nothing`.|424 (Object required)|
|The collection's `VB_UserMemId = -4` member returns `Nothing`.|451 (Property let procedure not defined and property get procedure did not return an object)|
|The collection is a live object with no `VB_UserMemId = -4` member, or the enumerator it returns has no `MoveNext` and `Current`.|438 (Object doesn't support this property or method)|
|The collection is anything else (a scalar).|13 (Type mismatch)|

An error in the header that `On Error Resume Next` goes past goes on at the statement after the header, which is
usually the first of the body or the `Next`. A `Next` that directly follows its header on the header's
line (`For Each v In w: Next`) is part of the header's statement. The error goes on past it, and the `Next` does not run:
the control variable keeps its value, and `Err` the header's error. This is what MS-VBA does, observed in Excel
(64-bit, en-US).

MS-VBAL does not separately call out an array that was never initialized. MS-VBA raises error 92 for it, because
the collection itself was never set up; a declared array with zero elements is the "no elements" case instead.

MS-VBAL requires the collection to be an array or an enumeration-capable object reference, and does not say which
error a collection that is neither raises. RD-VBA raises 424, 438 or 13 for one, as the table gives, and 451 for an
enumeration member that returns `Nothing`, as MS-VBA does. The error identifiers are listed in
[**RD-VBAL §2.6.3** Runtime Errors](rd-vbal.2.6.3.runtime-errors.md).

## 5.4.2.4.1 Array Enumeration Order

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.2.4.1** Array Enumeration Order](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/ce63be3a-aa7a-4f5f-bcf8-a2d266bf7cfc).

The element block of an array value is stored and addressed in column-major order, which is the traversal order
**MS-VBAL §5.4.2.4.1** mandates: the first subscript varies fastest, matching an OLE `SAFEARRAY`
([**RD-VBAL §2.5.2.1.2** Array Values](rd-vbal.2.5.2.1.2.array-values.md)).

`VBArrayValue.ElementAt(flatIndex)` therefore walks the array in enumeration order directly, with no per-dimension
subscript arithmetic. The index a `ForEachState` holds is this flat index.

## Implementation

- `ProcedureExecutor.ExecuteForEachOpener` unwraps a
  [VBVariantValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBVariantValue.html) before matching a wrapped array
  ([**RD-VBAL §5.5.1.2** Runtime semantics](rd-vbal.5.5.1.2.runtime-semantics.md), Let-coercion to Variant).
- `ForEachOpener` stores a `ForEachState` holding the control symbol and expression, the array, and a flat index.
  The state is read via [ICallStackFrame](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ICallStackFrame.html)`.TryGetForEachState`, and
  written via `CallStackFrame.SetForEachState`.
- A `For Each` loop's state is an enumeration cursor, so it has its own type, `ForEachState`
  ([**RD-VBAL §3.5.4** Execution](rd-vbal.3.5.4.execution.md)).
- `ForEachNext` reads the state back via `Instruction.Matching`, the same field that `ForNext` and `Case` headers use.
- The enumeration-member lookup uses
  [VBReturningMemberSymbol](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.Abstract.VBReturningMemberSymbol.html),
  [SymbolProperties](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.Abstract.SymbolProperties.html)`.UserMemId` and
  [WellKnownDispIds](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.WellKnownDispIds.html)`.NewEnum` on the class of the
  object ([**RD-VBAL §6.1.3.1** Collection Object](rd-vbal.6.1.3.1.collection-object.md)).
- A plain array-typed variable read back as an expression
  ([SimpleNameExpressionNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Expressions.SimpleNameExpressionNode.html), the ordinary
  shape of `arr` in `For Each item In arr`) yields the array value stored in it:
  [VBArrayType](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.VBArrayType.html)`.CreateValue` unboxes the
  [VBRuntimeArrayValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Runtime.VBRuntimeArrayValue.html) that `SymbolAddressTable`
  boxed for the variable, and returns the same instance with its cells intact
  ([**RD-VBAL §2.5.2.1.2** Array Values](rd-vbal.2.5.2.1.2.array-values.md)).
