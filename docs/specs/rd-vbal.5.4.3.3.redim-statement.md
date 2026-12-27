# 5.4.3.3 ReDim Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.3.3** ReDim Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/22b5d372-0a54-4617-9462-4934b5edc88c).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[RedimDeclarationNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Declarations.RedimDeclarationNode.html)|`Simple`|One node per comma-separated `ReDim` target. The node is a declaration and a statement at once: it declares the name it may introduce, and it executes where it appears. Its `Target` is an expression: a `SimpleNameExpressionNode` (`a`), or a `MemberAccessExpressionNode` (`obj.Buffer`, `Me.Buffer`, `.Buffer`) with the owner as the expression it is.|
|[RedimBoundsNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Declarations.RedimBoundsNode.html)|None|The dimension clause of one target, holding one [RedimDimensionNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Declarations.RedimDimensionNode.html) per dimension.|

See [**RD-VBAL §3.4.2** Simple Statements](rd-vbal.3.4.2.simple-statements.md).

## Static Semantics

`ReDim` may be used to declare a `VBResizableArrayValue`, or to redimension an already-declared
`VBResizableArrayValue`. It is invalid to use `ReDim` with a `VBFixedSizeArrayValue`. See
[**RD-VBAL §2.4.1** Intrinsic Types](rd-vbal.2.4.1.intrinsic-types.md).

The target name of a `ReDim` statement "is first matched as a simple name expression" (**MS-VBAL §5.4.3.3**), and
what it matches decides what the statement is. A match is a variable or a constant - of the procedure, of the module,
of another module, of a library - a member of an enumeration, or the result of the function the `ReDim` is in. A
procedure, a function of a library, a module or a project is no match, as **MS-VBA** has it (recorded in Excel):

|Target name|Example|The `ReDim` statement is|
|---|---|---|
|A resizable array or a `Variant`, of the procedure, the module or another module, bare or qualified; the result of the function the `ReDim` is in, when it is declared as either|`ReDim Items(3)` of another module's `Public Items() As Long`|A re-dimension of that array.|
|A fixed-size array|`ReDim Grid(3)` of `Public Grid(2) As Long`|[VBC09357](../diagnostics/vbc09357.md) _Array already dimensioned_.|
|A variable of another type, a constant, a member of an enumeration, the function's own result when it is declared as another type|`ReDim Count(1)` of a `Long`, `ReDim vbCrLf(1)`, `ReDim Red(1)`|[VBC09307](../diagnostics/vbc09307.md) _Expected array_.|
|Nothing that matches: no name, a procedure, a function of a library, a module|`ReDim Totals(12)`, `ReDim Left(1)`|An implicit declaration of a new array, which hides what the name otherwise is.|
|A name with no declaration that the procedure uses before its first `ReDim`: written, read, or on a line that never runs|`y = 5`, then `ReDim y(2)`|A re-dimension of the variable that earlier use declared implicitly (**MS-VBAL §5.6.10**), a `Variant`, with [RDC11022](../diagnostics/rdc11022.md) (Warning).|

The last two rows are told apart by the text of the procedure, not by what runs, as **MS-VBA** tells them apart: a name
used anywhere before the first `ReDim` of it is a variable declared implicitly there; a name used only after it is the
array the `ReDim` declared (recorded in Excel).

**MS-VBA** then refuses the `ReDim` of the implicit variable at compile time, _Invalid ReDim_. **MS-VBAL** makes that
variable a `Variant`, which a `ReDim` re-dimensions, and vb6.exe runs it so. RD-VBA does what the specification says,
and warns that MS-VBA refuses it ([RDC11022](../diagnostics/rdc11022.md)). Under `Option Explicit` no use declares anything: the
`ReDim` declares the array from where it is, and a use of the name before it is [VBC09302](../diagnostics/vbc09302.md) _Variable not defined_, in
MS-VBA as in RD-VBA (recorded in Excel).

For an implicit `ReDim` declaration:

- The declaration pass introduces a procedure-local
  [VBResizableArrayType](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.VBResizableArrayType.html) symbol.
- The procedure-local symbol is marked as `ReDim`-introduced.
- The implicit declaration is legal under `Option Explicit`; see
  [**RD-VBAL §5.2.1** Option Directives](rd-vbal.5.2.1.option-directives.md).
- A later analysis pass raises a semantic flag at the site of the implicit declaration; see
  [**RD-VBAL §1.1.3** Core Semantic Flags](rd-vbal.1.1.3.core-semantic-flags.md). The declaration says so
  (`DeclarationFact.DeclaredBy` is `ReDim`), and [RDC00114](../diagnostics/rdc00114.md) _Implicit array declaration_
  suggests a `Dim` before it.
- The declaration pass composes the workspace twice. In the second pass, the local the first pass declared for the
  `ReDim` is the first thing its name resolves to; what else it matches is looked up from the module, past the
  procedure's locals, so that a `ReDim` of another module's array is a re-dimension of it.

### The `As` clause

A `ReDim` that re-dimensions a declared resizable array may restate its element type in an `As` clause. The type it
states must be the element type the array is declared with, `As New` included: a `ReDim … As New` of an array that is
not declared `As New`, or a plain `As` of one that is, changes the type of its elements too. A `ReDim` that changes
the element type is compile error [`VBC09369`](../diagnostics/vbc09369.md) _Can't change data types of array
elements_, as it is in **MS-VBA**:

|Declaration|`ReDim`|Outcome|
|---|---|---|
|`Dim a() As Long`|`ReDim a(1) As Long`|Valid.|
|`Dim a() As Long`|`ReDim a(1) As String`|`VBC09369`.|
|`Dim a() As Collection`|`ReDim a(1) As New Collection`|`VBC09369`.|
|`Dim a() As New Collection`|`ReDim a(1) As Collection`|`VBC09369`.|
|`Dim a() As Collection`|`ReDim a(1) As Collection`|Valid.|
|`Dim a() As New Collection`|`ReDim a(1) As New Collection`|Valid.|

> [!IMPORTANT]
> **MS-VBAL §5.4.3.3** says the `As` clause of a `ReDim` MUST NOT be an `As New` clause. **MS-VBA** compiles
> `ReDim … As New` of an array declared `As New` of the same class, and runs it (recorded in Excel); so does
> **RD-VBA**. Its elements are automatic instantiation variables, as the declaration's are
> ([**RD-VBAL §5.2.3** Module Declarations](rd-vbal.5.2.3.module-declarations.md), §5.2.3.1.4).

`ReDim` bounds are ordinary run-time expressions, not constant expressions. A `ReDim` bound is therefore an
expression node, and not the verbatim text a declared array bound keeps
([**RD-VBAL §5.4.3.1** Local Variable Declarations](rd-vbal.5.4.3.1.local-variable-declarations.md)). `ReDim
Grid(1 To n)` is legal, and `n` is not knowable before the statement runs.

What is wrong in a bound is found when the program compiles, as in any other expression: under `Option Explicit`, a name that
nothing declares is [`VBC09302`](../diagnostics/vbc09302.md) _Variable not defined_.

A dimension declared without a lower bound has no lower-bound node. The effective lower bound is the module's
`Option Base` ([**RD-VBAL §5.2.1** Option Directives](rd-vbal.5.2.1.option-directives.md)), which is a run-time
dial rather than something the statement wrote.

## Runtime Semantics

`ReDim` evaluates each bound where the statement stands, then re-allocates the array. Every bound is evaluated before
an upper bound below its lower raises its error, in whichever dimension it is: a function called for a later bound is
called, and a later bound that is no number raises `13`, or `6` when it overflows, as **MS-VBA** has it (recorded in
Excel).

The bounds are evaluated first, then the target, its index lists from the last back to the first, as **MS-VBA** does (recorded in Excel):
`ReDim Recs(F()).Kids(G()).Vals(H() To I())` calls `H`, `I`, `G`, `F`. An error raised while a bound is evaluated comes before one of
the target. An upper bound below its lower raises its error once the target is evaluated. Each target of a
comma-separated list is re-dimensioned in turn, its own bounds first. The array is read after the bounds: when a function called for a bound
re-dimensions that array, `ReDim Preserve` keeps the elements of the new one. A bound of a locked array is evaluated before error 10.

|Target|Effect|
|---|---|
|A resizable array|Re-dimensioned.|
|A `Variant` holding an array|Re-dimensioned. The variable keeps storing a `Variant`.|
|A `Variant` holding anything else|Becomes an array: a number, a `String`, an object or `Null`, and the `Empty` a `Variant` starts as.|
|A `Variant` holding anything but an array, with `Preserve`|Runtime error 13, `Type mismatch`, the `Empty` a `Variant` starts as included. The `Variant` keeps what it held.|

**MS-VBAL §5.4.3.3** says "Runtime Error 13 is raised if the declared type of a redimensioned variable is `Variant` and its value type is not an array". RD-VBA
reads the sentence as **MS-VBA** does (recorded in Excel): as a `ReDim Preserve`'s, the one that has the elements of an array to keep. A `ReDim` without
`Preserve` keeps nothing of what the `Variant` held, and makes it an array whatever that was.

Each bound is Let-coerced to `Long`, as any other subscript is ([**RD-VBAL §5.6.13**](rd-vbal.5.6.13.index-expressions.md#subscripts)). What an upper bound
below its lower bound does depends on what is re-dimensioned and by how much (recorded in Excel):

|Re-dimensioned|Upper bound|Error|The variable|
|---|---|---|---|
|A variable declared as an array, without `Preserve`, a parameter declared as one (`v() As Long`) too|below the lower, in any dimension|9, `Subscript out of range`|Loses its dimensions, as `Erase` leaves it.|
|A variable declared as an array, with `Preserve`|below the lower|9|Keeps its bounds and its elements.|
|A `Variant`, a `Variant` reference parameter given a variable declared as an array too|one below the lower (`5 To 4`), in any dimension, whatever the others are|9|Keeps what it held: an array, a number, `Empty`.|
|A `Variant`|further below (`5 To 3`), in one dimension or several, none of which is one below|7, `Out of memory`|Is left `Empty`, whatever it held (vb6.exe does the same for one dimension).|
|A `Variant` reference parameter given a variable declared as an array (`G a`, of `Sub G(v)`)|further below, none one below|7|The caller's array loses its dimensions, as `Erase` leaves it: it is still declared an array.|
|A `Variant` that holds an array, with `Preserve`|below the lower|9|Keeps the array.|
|A `Variant` that holds no array, with `Preserve`|below the lower|13, `Type mismatch`|Keeps what it held.|

Without `Preserve`, every element of the re-dimensioned array is its element type's default value.

### Preserve

`Preserve` keeps the elements that still fit. It may change the upper bound of the last dimension, and nothing
else:

|Change|Result|
|---|---|
|Any, of an array that was never dimensioned|Allowed: there is nothing to preserve, and the array is dimensioned, as by a `ReDim` without `Preserve` (**MS-VBA**, recorded in Excel).|
|The upper bound of the last dimension|Allowed.|
|The upper bound of any other dimension|Runtime error 9, `Subscript out of range`.|
|The lower bound of any dimension|Runtime error 9, `Subscript out of range`.|
|The number of dimensions|Runtime error 9, `Subscript out of range`.|

An element the resized array has and the original did not is its element type's default value. An element at an
index now outside the array's bounds is discarded.

A `ReDim` of a variable that is currently locked is runtime error 10, `This array is fixed or temporarily locked` (**MS-VBAL §5.4.3.3**: "locked by a ByRef
formal parameter"). An array is locked, as MS-VBA has it, while an activation on the call stack has an element of it as a `ByRef` parameter (`Hold arr(1)`),
while a `For Each` over it runs, or while a `With` block of a record in it is open
([**RD-VBAL §5.4.2.21**](rd-vbal.5.4.2.21.with-statement.md#arrays-the-block-locks)); the lock is gone once the call returns, the loop is over, or the block ends
([ICallStackFrame](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ICallStackFrame.html)`.LocksArray`). A locked array is not erased either, nor assigned another
array (`arr = other`): error 10 too.

An element declared as a class or as `Object` locks its array when the parameter is of the element's declared type. A `ByRef` class or `Object` parameter of
another type is a variable of its own ([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#an-object-variable-of-another-type)),
and the array is not locked: with `Items() As Box`, `ReDim Preserve Items(0 To 5)` in a procedure given `Items(1)` is error 10 when the parameter is `As Box`,
and resizes the array when it is `As Object` (recorded in Excel). `Items(1)` is then found again in the new array when the procedure returns, and is error 9
(Subscript out of range) when the new array has no such element.

A fixed-size array can't be re-dimensioned either. A `ReDim` of one is a compile error where it is declared, but a
resizable array parameter can be bound to one ([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)):
a `ReDim` of that parameter, with `Preserve` or without, is runtime error 10, and the array keeps its bounds.

> [!IMPORTANT]
> The whole array passed by reference does **not** lock it, which is what MS-VBA does (recorded in Excel) and not how §5.4.3.3 reads: the parameter is another
> name for the variable, a `ReDim` of either is a `ReDim` of both, and each sees the dimensions the other gives it. RD-VBA does what MS-VBA does. The new array is
> written where the variable is, which is what keeps the parameter's name for it.

A `Variant` reference parameter - `a As Variant`, or `a` with no type - given an array variable is that variable too
([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)): a `ReDim` of the parameter re-dimensions the caller's array, which keeps
the element type it is declared with (`TypeName` is still `Long()`), and a `ReDim Preserve` keeps its elements. A fixed-size array given to one is runtime
error 10, and keeps its bounds, as **MS-VBA** has it (recorded in Excel).

What the variable is declared as is what the `ReDim` can't change. A variable that is no array - a `Long`, a `String`, an `Object` - given to such a parameter is
runtime error 13 _Type mismatch_, with `Preserve` or without, and keeps what it held; so is an array of `Long` re-dimensioned `ReDim a(5) As String` through
it (recorded in Excel).

### The most elements an array holds

The most elements an array in RD-VBA holds, in every dimension together, depends on their type
([VBArrayValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBArrayValue.html)`.MaximumLengthOf`):

|Element type|Most elements|What sets it|
|---|---|---|
|`Byte`|2,147,483,591|The elements are the bytes of one block, and a block is at most 2,147,483,591 bytes.|
|`Integer`, `Boolean`|1,073,741,795|The same block, at 2 bytes an element.|
|`Long`, `Single`, an `Enum`, a 32-bit `LongPtr`|536,870,897|The same block, at 4 bytes an element.|
|`LongLong`, `Double`, `Currency`, `Date`, a 64-bit `LongPtr`|268,435,448|The same block, at 8 bytes an element.|
|A user-defined type|16,777,216 (2<sup>24</sup>), or fewer|As many records as one block holds the fixed-width fields of: 8,134,407 of a record of 33 `Double`s.|
|`Variant`, `String`, an object|16,777,216 (2<sup>24</sup>)|An element can be an object of the runtime, many times the size of its data.|
|Any type, in a fixed-size array that is a field of a user-defined type|16,777,216 (2<sup>24</sup>)|The array is part of the record.|

A `ReDim` of more, with `Preserve` or without, is runtime error 7, `Out of memory`, before any element is made. A fixed-size array declared with more is the
compile error [VBC09380](../diagnostics/vbc09380.md) _Out of memory_, except for an array of records: more than 16,777,216 of them is the compile error, and
fewer that are still more than one block holds, such as 16,000,000 of a record of 33 `Double`s, compile and are an array there is no memory for.

An array within the limit takes memory that may not be there. The elements of an array of numbers or records that are 16 MB or more are given their memory when
the array is made, and an array there is no memory for is runtime error 7:

- at the `ReDim`, or at an assignment that copies an array of numbers;
- for a local or `Static` array, at the call of the procedure that declares it, which does not run, and whose caller handles the error;
- for an array of a standard module, as the program starts: no code of the program runs, so none can handle the error.

A smaller array takes its memory when its first element is written.

A `ReDim` without `Preserve` that is out of memory has let go of what the variable held: a variable declared as an array loses its dimensions, a local or a
module's, directly or through a reference parameter, through two calls too; a `Variant` is left `Empty`, a `ByVal` parameter's copy too, and the caller's array
is untouched. A `ReDim Preserve` that is out of memory keeps what the variable held, a `Variant`'s copy too, through a parameter or not.

> [!NOTE]
> MS-VBA (64-bit) allocates an array as long as the memory for its data is there: `ReDim b(2147483647) As Byte`, a billion `Long`s, `Dim b(100000000) As Byte`
> (recorded in Excel). RD-VBA allocates the last, and not the others: the first is 57
> bytes more than its largest block, and the `Long`s are 4,000,000,000. The limits are RD-VBA's own, and the error is the one MS-VBA raises for memory it doesn't have. What a
> `ReDim` that is out of memory leaves is MS-VBA's for an array it can't allocate - 2,147,483,648 `Long`s, 65535³ `Integer`s - with `Preserve` or without
> (recorded in Excel); for a smaller array that RD-VBA can't hold, it is RD-VBA's choice.
>
> RD-VBA deliberately diverges from MS-VBA for `ReDim x(-2147483648 To 2147483647)` of `Variant`s, the 2<sup>32</sup> elements of every `Long` subscript.
> MS-VBA accepts the bounds and holds no elements, as its count of them wraps to 0: the bounds read as they are declared, and `x(1)` of a copy of it is an
> error (recorded in Excel). RD-VBA raises error 7, as for any other array it can't hold.

A target that is a member access - the field of a record (`r.Buffer`, `.Buffer` in a `With r` block), a variable of a module named through it
(`Module1.Buffer`) - is an expression: the array is read from it, and the new array is written back through it, as an assignment to it is. The target is
evaluated once: `ReDim Recs(NextRow()).Vals(1 To 4)` calls `NextRow` once
([exception](rd-vbal.5.4.3.8.let-statement.md#targets-reached-through-a-variant)). The element type of an array that has no dimensions yet is
the one the member is declared with.

A member of an object is not re-dimensioned, as MS-VBA has it (recorded in Excel), whatever the member is: of an object whose class is declared, it is the
compile error [`VBC09316`](../diagnostics/vbc09316.md) _Method or data member not found_, and of an `Object` [`VBC09306`](../diagnostics/vbc09306.md) _Invalid
ReDim_, in a `With` block too. A member of a `Variant` compiles; the member is read as a value when the statement runs, which is what is re-dimensioned, and the
member is as it was afterwards - a `Variant` that holds no object is error 424.

> [!NOTE]
> **Extension point:** nothing in the runtime prevents re-dimensioning an object's array through the object, by writing it back through the member.
> RD-VBA does what MS-VBA does, so that a compile error is where it is expected; a language-level extension can allow it.

## Implementation

|Type or member|Role|
|---|---|
|`RedimDeclarationNode`|One `ReDim` target (**RDCore.SDK**).|
|`RedimBoundsNode`, `RedimDimensionNode`|The dimension clause, as expression nodes (**RDCore.SDK**).|
|[VBLocalVariableSymbol](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBLocalVariableSymbol.html)`.DeclaredBy`|[LocalDeclarationKind](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.LocalDeclarationKind.html)`.ReDim` marks a local introduced by an implicit `ReDim` declaration.|
|[ModuleDirectives](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.ModuleDirectives.html)`.Base`|The module's `Option Base`, which an omitted lower bound takes (**RDCore.SDK**).|
|`RDCore.Runtime.Semantics.Statements.ArrayStatementRuntimeSemantics`|Evaluates the bounds and re-allocates the array; see [**RD-VBAL §3.5.4** Execution](rd-vbal.3.5.4.execution.md).|
