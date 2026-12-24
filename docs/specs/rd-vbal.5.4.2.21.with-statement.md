# 5.4.2.21 With Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.2.21** With Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/52caae3d-3ded-436f-a36a-8d5a30c21600).

## Syntax

|AST node|Instruction kind|Notes|
|---|---|---|
|[WithStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.WithStatementNode.html)|`With`, `EndWith`|The opener's `Instruction.End` is right past the block, past its `EndWith`.|

`With...End With` is a block statement
([**RD-VBAL §3.4.1** Block Statements](rd-vbal.3.4.1.block-statements.md)). Its opener lowers to the
`InstructionKind` `With`, and its `End With` to an
`EndWith` whose `Matching` is the opener ([**RD-VBAL §3.5.2** Instruction](rd-vbal.3.5.2.instruction.md)). The
`EndWith` is outside the block: it is reached by running through the block, and a jump out of the block, to the
opener's `End` or beyond, goes past it.

## Static Semantics

What a `With` block is about is an object, a record of a user-defined type, or a `Variant`: what its `.Member`
references can be members of. Any other value is
[VBC09378](../diagnostics/vbc09378.md) _With object must be user-defined type, Object, or Variant_, as **MS-VBA** has
it (recorded in Excel): a variable of an intrinsic type (`With n`), a literal or an operator's result (`With 5`,
`With n + 1`), a project, a module or an Enum type (`With VBA`, `With Strings`, `With Color`). `With Nothing` compiles.
The error is reported once: the body is still in a `With` block, of a target whose type is not known.

In the code of a Visual Basic 6.0 UserControl, `With UserControl` is about the control, through the members of its
[base class](rd-vbal.2.3.1.3.name-resolution.md#the-base-class-of-a-usercontrol): `.BackColor` is the base class's, even where
the control declares a `BackColor` of its own, and `.Text1` is the control `Text1` of its designer.

Lowering records the enclosing `With` block on every instruction inside it
([**RD-VBAL §3.5.3** Lowering Block Statements](rd-vbal.3.5.3.lowering-block-statements.md)):

- Every instruction lexically inside a `With` block, however deeply nested (through an `If` or a loop), carries
  `Instruction.EnclosingWith` set to that `With`'s opener offset.
- When lowering leaves a `With` block, `EnclosingWith` is restored to its value before the block.
- `EnclosingWith` is computed once, at lowering time. It is not tracked as a runtime stack the interpreter
  pushes and pops.

Because `EnclosingWith` is static, a `GoTo` into or out of a `With` block leaves no stale state to unwind
([**RD-VBAL §5.4.2.12** GoTo Statement](rd-vbal.5.4.2.12.goto-statement.md)).

## Runtime Semantics

The executor runs the `With` instruction as follows:

1. The header expression (the target) is evaluated once.
2. The target is Set-coerced or Let-coerced:
   - a class-valued target is Set-assigned through
     `ISetCoercionRuntimeSemantics`
     ([**RD-VBAL §5.5.2.2** Runtime semantics](rd-vbal.5.5.2.2.runtime-semantics.md));
   - a UDT-valued target is Let-assigned through `ILetCoercionRuntimeSemanticsProvider.EvaluateLetCoercionSemantics`
     directly.
3. The result is stored on the activation, keyed by the `With` instruction's own offset, and an object is held:
   counted as a reference until the `EndWith`.
4. Execution falls through into the body.

The `EndWith` forgets the stored target and lets go of the object, which then terminates if nothing else holds it.

Every `Simple` and `ConditionalBranch` instruction's `RuntimeEvaluationContext` is recomputed before each
dispatch, from `Instruction.EnclosingWith` ([**RD-VBAL §3.5.4** Execution](rd-vbal.3.5.4.execution.md)). A
`.Member` or `!member` with-expression then resolves against the innermost enclosing `With`'s stored target,
however control reached the instruction, including via `GoTo`
([**RD-VBAL §5.6.15** With Expressions](rd-vbal.5.6.15.with-expressions.md)).

A block's own expression is typed in the blocks around it, at run time as in the static semantics: in `With .Kid`, `.Kid` has the type the outer
block's object declares it with. That type decides how the inner block's members are called: late-bound when it is `Object` or `Variant`, and
through the interface when it is a class the object implements.

### The block variable

**MS-VBAL §5.4.2.21** says that a target "classified as a variable" *is* the `With` block variable, and that any
other target is held by an anonymous one. MS-VBA, which RD-VBA follows, does this for a record only: a record
variable is the block variable, and the block writes its fields where they are. A target that is an object is
held, whether a variable names it or not. The block reads the object the variable held when the `With` statement
ran, whatever the block assigns to the variable afterwards, and the object lives until `End With`:

```vb
Set Kept = New Widget
With Kept
    Set Kept = Nothing   ' the block still holds the Widget
    Debug.Print .Hello   ' works: Err.Number is 0
End With                 ' the Widget terminates here
```

The block holds its object from its `With` statement to its `End With`, wherever the program goes in between:

|How the program reaches an instruction of the block|`.Member`|
|---|---|
|By running through its `With` statement.|The object.|
|A `GoTo` out of the block and back in, or an error handler and `Resume Next` back in.|The object, still held.|
|A `GoTo` into the block, past its `With` statement.|Runtime error 91, `Object variable or With block variable not set`.|
|`Resume Next` past a `With` statement whose target raised an error: the body runs.|Runtime error 91.|
|A `GoTo` back into the block after its `End With` ran.|Runtime error 91.|

### Arrays the block locks

A block of a record in an array keeps its place in that array until its `End With`, or until the procedure returns,
wherever the program jumps in between. While it does, it locks the arrays its own expression subscripts, as MS-VBA
does (observed in Excel):

- each resizable array: `With a(0).Dyn(1)` locks `a(0).Dyn` and `a`, and leaves `a(1).Dyn` free;
- a fixed-size array that a resizable one comes after in the expression: `With f(0).Dyn(1)` locks `f`, and
  `With f(0).P` does not.

A `ReDim`, `ReDim Preserve`, `Erase` or array assignment (`a = b`) of a locked array is runtime error 10
([VBR00010](../diagnostics/vbr00010.md)), and leaves the array as it was
([**RD-VBAL §5.4.3.3** ReDim Statement](rd-vbal.5.4.3.3.redim-statement.md)). An `Erase` of a fixed-size array the
block does not lock resets its elements in place.

A nested block locks what its own expression subscripts after the dot, and the outer block locks the rest:

|Blocks open|Statement|Result|
|---|---|---|
|`With a(0)`, then `With .Dyn(1)`|`ReDim Preserve a(0).Dyn(3)` or `ReDim Preserve a(3)`|Runtime error 10: the inner block locks `a(0).Dyn`, the outer one `a`.|
|`With f(0)`, then `With .Dyn(1)`|`Erase f`|Not refused. `f` is erased at once: by name, `f(0).N` is 0 and `f(0).Dyn` has no elements.|
|`With a(0).Dyn(1)`|`a(0) = r`|Not refused. `a(0).Dyn` holds a copy of `r.Dyn`, which no block locks.|

**RD-VBA differs from MS-VBA:** a statement that is not refused and erases or replaces the array the block's record is
in (the last two rows) runs in RD-VBA as in MS-VBA, with no error. MS-VBA frees that array's memory while the block
still points into it, so what a read or a write through the block does is not defined. In RD-VBA the block keeps the
element it found: `.X` reads what the element held, and a write through the block changes only that element.

## Implementation

- `RDCore.Runtime.Execution.ProcedureExecutor` dispatches `With` instructions.
- `RDCore.Runtime.Semantics.Statements.WithStatementRuntimeSemantics` performs the Set-coercion or Let-coercion
  of step 2.
- The target is stored through `CallStackFrame.SetBlockState` and read back through
  [ICallStackFrame](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ICallStackFrame.html)`.TryGetBlockState`,
  keyed by the opener's offset. `Select Case` stores its selector the same way
  ([**RD-VBAL §5.4.2.10** Select Case Statement](rd-vbal.5.4.2.10.select-case-statement.md)); a single
  block-state value is enough for either.
- `RuntimeExpressionEvaluator` resolves the with-expression target through its `EnclosingWithTarget`
  resolution.
- `InstructionList.WithExpressionsOf` gives the expressions of the blocks an instruction is in, outermost first. The interpreter and the compiler
  both type a block's members from it.
- For a record, `SetBlockState` also keeps the arrays the block's expression subscripts, found by the same walk as
  the record's place; `CallStackFrame.LocksArray` checks them for every open block of the activation.
