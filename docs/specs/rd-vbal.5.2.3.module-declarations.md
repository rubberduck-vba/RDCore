# 5.2.3 Module Declarations

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.3** Module Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/b40b8d00-3348-43c1-9cfb-c0eadef565ee).

A standard module's non-`Private` members (an explicit `Public` / `Global` / `Friend`, or an implicit
procedure-like member) are also declared in the project scope. Because of this, a sibling module resolves them
without qualification ([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)).


## 5.2.3.1 Module Variable Declaration Lists

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.3.1** Module Variable Declaration Lists](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/0f9113df-fd9c-485a-9583-fdb0e9d68e1b).

When an array declaration specifies no _item type_, the declared item type of the array is `Variant`
([**RD-VBAL §2.4.1** Intrinsic Types](rd-vbal.2.4.1.intrinsic-types.md);
[**RD-VBAL §2.5.2.1.2** Array Values](rd-vbal.2.5.2.1.2.array-values.md)).

### 5.2.3.1.1 Variable Declarations

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.3.1.1** Variable Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/cf31e152-6b15-4ddd-a415-3257a30b1ac8).

Any variable declared with an `As New` clause is an _automatic instantiation variable_
([**MS-VBAL §2.5.1** Automatic Object Instantiation](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/fef06761-45b9-48c2-825c-b75c28aee9b5)).
Its symbol carries the `AutoInstantiated` property of
[SymbolProperties](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.Abstract.SymbolProperties.html)
([**RD-VBAL §2.5.1** Runtime Entities](rd-vbal.2.5.1.runtime-entities.md);
[**RD-VBAL §3.1.1** Attributes](rd-vbal.3.1.1.attributes.md)).

The default instance variable of a predeclared class is created as if declared `As New`
([**RD-VBAL §5.2.4** Class Module Declarations](rd-vbal.5.2.4.class-module-declarations.md), §5.2.4.1.2).

### 5.2.3.1.2 WithEvents Variable Declarations

This section corresponds to [**MS-VBAL §5.2.3.1.2** WithEvents Variable Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/f41f8ec5-7a2d-4797-8ba9-0e3b52113b9e).

A `WithEvents` variable is a variable of a class module whose declared type is a class with events. The symbol of such a variable has the `WithEvents` property (`SymbolProperties.WithEvents`), which the language server sets from the `WithEvents` keyword and sends to the environment host in its descriptor (`SymbolDescriptor.IsWithEvents`). The procedures of the module named `VariableName_EventName` handle that event of the object the variable holds ([**RD-VBAL §5.3.1.8**](rd-vbal.5.3.1.8.event-handler-declarations.md)). `WithEvents` in a standard module is [VBC09384](../diagnostics/vbc09384.md) _Only valid in object module_.

Assigning the variable with `Set` attaches its handlers to the object it is given, and detaches them from the object it held ([**RD-VBAL §5.4.3.9**](rd-vbal.5.4.3.9.set-statement.md)).

A `WithEvents` variable, written by its name alone, can't be the control variable of a `For Each` statement
([**RD-VBAL §5.4.2.4**](rd-vbal.5.4.2.4.for-each-statement.md)): [VBC09333](../diagnostics/vbc09333.md) _Variable required_.

The declared type must be a specific class with at least one event, and must not be the class of the module containing the
declaration; `ClassModuleEventSemantics` reports one
that is not as [VBC09324](../diagnostics/vbc09324.md). A type that is not resolved is not reported.

### 5.2.3.1.3 Array Dimensions and Bounds

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.3.1.3** Array Dimensions and Bounds](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/7c97ad30-4b76-45d9-9827-7455f98a5503).

The _declaration pass_ binds the _declared type_ of an array symbol from the _array-dim clause_ alone, before any
bound is evaluated ([**RD-VBAL §2.4.1** Intrinsic Types](rd-vbal.2.4.1.intrinsic-types.md)).

An _array declaration_ creates an _array value_ of the appropriate _array type_ in the _scope_ of the declaration
([**RD-VBAL §2.5.2.1.2** Array Values](rd-vbal.2.5.2.1.2.array-values.md)):

|Array-dim clause|Example|Declared type|Array value created|
|---|---|---|---|
|One or more _bounds_ (dimension specifications)|`Dim g(1 To 3, 0 To 4) As Long`|[VBFixedSizeArrayType](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.VBFixedSizeArrayType.html)|[VBFixedSizeArrayValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBFixedSizeArrayValue.html)|
|An empty `()` clause|`Dim b() As Long`|[VBResizableArrayType](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.VBResizableArrayType.html)|[VBResizableArrayValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBResizableArrayValue.html)|
|An empty `()` clause, with a `Byte` _item type_|`Dim b() As Byte`|[VBResizableByteArrayType](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.VBResizableByteArrayType.html)|[VBResizableByteArrayValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Intrinsic.VBResizableByteArrayValue.html)|

An array has up to 60 dimensions.

An array is declared by the `()` after its name, and only so: a trailing `()` on the `As` clause (`As Long()`, the `array-designator` of
**MS-VBAL §5.3.1.4**) is the type of what a `Function`, a `Property Get` or a `Declare`'s `Function` returns, and is a syntax error anywhere else, as it
is in **MS-VBA** (recorded in Excel): a variable of a module, a local (`Dim`, `Static`), a field of a `Type`, a constant, a parameter (of a procedure, an
event or a `Declare`), or the `As` clause of a `ReDim`. `DeclarationStaticSemanticsEvaluator.CheckSyntax` reports it.

|Declaration|Outcome|
|---|---|
|`Function F() As Long()`, `Property Get P() As Long()`, `Declare Function F Lib "…" () As Long()`|Valid: what is returned is an array of `Long`.|
|`Dim b As Long()`, `Public b As Long()`, `Static s As Long()`, `F As Long()` in a `Type`|[VBC00001](../diagnostics/vbc00001.md) _Syntax error_. Write `Dim b() As Long`.|
|`Sub X(a As Long())`, `Event E(a As Long())`|`VBC00001` _Syntax error_. Write `Sub X(a() As Long)`.|
|`ReDim a(2) As Long()`, `Const K As Long() = 1`|`VBC00001` _Syntax error_.|

Resolving an omitted _lower bound_ against `Option Base` is specified in
[**RD-VBAL §5.2.1** Option Directives](rd-vbal.5.2.1.option-directives.md) (§5.2.1.2).

A bound is a constant expression Let-coerced to `Long`, reduced when the module is compiled, of a variable, a local and a
field of a `Type` alike, as **MS-VBA** reduces it (recorded in Excel):

|Bound|Example|Outcome|
|---|---|---|
|No constant expression|`Dim a(n) As Long`, `X(Count) As Long` in a `Type`|[VBC09350](../diagnostics/vbc09350.md) _Constant expression required_|
|Past the range of a `Long`, written or given by a constant|`Dim a(1E10) As Long`, `Const K = 1E10: Dim a(K) As Byte`|[VBC09352](../diagnostics/vbc09352.md) _Overflow_|
|An upper bound below the lower one|`Dim a(5 To 1) As Long`, `Dim a(-1) As Long`|[VBC09365](../diagnostics/vbc09365.md) _Range has no values_|
|A fraction, or a `String` that reads as a number|`Dim a(2.6) As Long`, `Dim a("3") As Long`|Valid: the bound is rounded half to even, or read, as Let-coercion to `Long` does: `3`.|
|`Len` or `LenB` of a constant expression|`Const K = "abcd": Dim a(Len(K)) As Long`|Valid: `4`, and `8` for `LenB`, of a local and of a module's variable alike. **MS-VBAL §5.6.16.1** lists both among constant expressions; MS-VBA admits them in a bound (recorded in Excel), though not in the value of a `Const`: see below.|

**MS-VBAL §5.6.16.1** lists `Len` and `LenB` among constant expressions, and so a valid value of a `Const`. MS-VBA refuses them in a `Const` of a module, and
`LenB` in one of a procedure, with [VBC09350](../diagnostics/vbc09350.md) _Constant expression required_ (recorded in Excel), and so does RD-VBA: that is no
check MS-VBA skips but one it adds, so no warning goes with it.

**RD-VBA differs from MS-VBA:** a `Const` of a procedure valued `Len` of a constant (`Const K3 = Len(K)`) compiles in MS-VBA, inconsistently, and running it crashed the host. RD-VBA
compiles it, gives it the length MS-VBAL gives it (`4`), and warns with [RDC11021](../diagnostics/rdc11021.md). `String * Len(K)` is a syntax error in both.

### 5.2.3.1.4 Variable Type Declarations

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.3.1.4** Variable Type Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/d27d3dae-ac46-4113-8927-c7f60d844dbf).

A declared type name binds in the _type binding context_. With the
`CompositeSymbolResolver`, a module's `As SomeType`
binds to a sibling module's `Type` or `Enum`, or to a class, not only to a reserved data-type name
([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)). A name that binds an `Enum` type, of the
workspace or of a library, declares a `Long` ([**RD-VBAL §5.2.3.4** Enum Declarations](#5234-enum-declarations)). A
name that binds a procedural module or a project is not a type, and the declaration is the error
[**RD-VBAL §5.6.16.7** Type Expressions](rd-vbal.5.6.16.constrained-expressions.md#56167-type-expressions) lists for it. A type of the project ranks
ahead of a library's procedural module of the same name ([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md#lookup-order)).

The length of a fixed-length `String * n` is "the data value of its `<INTEGER>` element or the data value referenced by
its `<constant-name>` Let-coerced to declared type Long", reduced when the module is compiled, wherever it is written:
a variable, a local, an element of an array, a field of a `Type`, the `As` clause of a `ReDim`. A `K` declared in each branch of an `#If` has the value of the
live one (**MS-VBAL §3.4**), and a name in the value of `K` means what it means where `K` is declared (**MS-VBAL §5.6.10**). **MS-VBA** refuses
what is not a length:

|Length|Example|Outcome|
|---|---|---|
|1 to 65526, written or given by a constant or an `Enum` member|`String * 10`, `String * &H10`, `String * Red`|Valid.|
|A constant whose value is an expression|`Const K = 1 + 2: … String * K`|Valid: `3`.|
|A constant whose value names one of another module|`Const K = Other.Limit + 1: … String * K`|Valid: `Other.Limit` and one more. The length itself is one name: `String * Other.Limit` is a syntax error.|
|A constant made of one that has a declared type|`Const J As Integer = 2.5: Const K = J * 3`|Valid: `6`. `J` is `2`.|
|A constant whose value is a fraction or a numeric `String`|`Const K = 2.5`, `Const K = "3"`|Valid: `2` and `3`, as Let-coercion to `Long` has them.|
|A `String`, not empty, that reads as no number|`Const K = "abc": … String * K`|[VBC09310](../diagnostics/vbc09310.md) _Type mismatch_|
|Less than 1, or more than 65526|`String * 0`, `String * 65527`, `Const K = 70000: … String * K`|[VBC09375](../diagnostics/vbc09375.md) _Invalid length for fixed-length string_|
|A number written past 65535, or no integer|`String * 65536`, `String * 1.5`|[VBC00001](../diagnostics/vbc00001.md) _Syntax error_|
|A name that is no constant|`String * n`, a variable|[VBC09350](../diagnostics/vbc09350.md) _Constant expression required_|
|A name nothing declares, under `Option Explicit`|`String * NoSuch`|[VBC09302](../diagnostics/vbc09302.md) _Variable not defined_|

**MS-VBAL §5.2.3.1.4**: the type specified in an `As New` clause must be a named class, and must be creatable unless
it is declared in the same project. `DeclarationStaticSemanticsEvaluator` checks every declaration that has an
`As New` clause - a variable, a field, an array (its element type), a field of a `Type` - as **MS-VBA** does
(recorded in Excel):

|`As New` of|Outcome|
|---|---|
|A class of the project, creatable or not (`VB_Creatable = False`)|Valid.|
|A class its library says can be created (`As New Collection`)|Valid.|
|A class its library says can be created, and whose objects are never created (`As New ErrObject`)|Valid, and Warning [`RDC11028`](../diagnostics/rdc11028.md): each reference that creates the object raises run-time error -2147221164 _Class not registered_.|
|An interface of a library, or a class its library does not say can be created (`As New Font`, `As New Office.CommandBarButton`, `As New VBA.SubMatches`)|Compile error [`VBC09368`](../diagnostics/vbc09368.md) _Invalid use of New keyword_.|
|A user-defined type, or an `Enum` (of the project or of a library)|`VBC09368`.|
|A `WithEvents` variable (`Private WithEvents w As New Widget`, **MS-VBAL §5.2.3.1.2**)|`VBC09368`.|
|An intrinsic type (`As New Long`, `As New String`, `As New Variant`, `As New Object`)|Compile error [`VBC00001`](../diagnostics/vbc00001.md) _Syntax error_: `New` is followed by a type name no class can have.|

`As New` of a class of a project the project references, when the class is not creatable (`VB_Creatable = False`), is `VBC09368` as well: only
its own project creates its objects (**MS-VBAL §5.2.3.1.4**, **MS-VBAL §5.2.4.1.1**). The code of that project declares it `As New` as the project's
own code does.

An automatic instantiation variable that is _dependent_ on another (**MS-VBAL §2.5.1**) is created on its first
reference too:

|Variable|Example|First reference|
|---|---|---|
|An element of an array declared `As New`|`Dim a(1 To 3) As New Collection`, then `a(2).Add 1`|Creates the object of that element, and only that one.|
|A field of a `Type` declared `As New`|`Dim r As TRecord`, then `r.Items.Add 1`|Creates the object of that field. A copy of the record (`r2 = r`) holds the same object.|
|A field of a class module declared `As New`|`Public Items As New Collection`, then `obj.Items.Count`|Creates the object of that field, of that object.|

Each is never `Nothing` when it is referred to: after `Set a(2) = Nothing`, the next reference to `a(2)` creates another
object.

### 5.2.3.1.5 Implicit Type Determination

This section corresponds to [**MS-VBAL §5.2.3.1.5** Implicit Type Determination](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/6df70c22-dc30-45d0-b8a7-9a0fb4f068b3).

A variable, a parameter, or the result of a `Function` or a `Property Get`, declared with no `As` clause and no type character, has the
type of the `Def<Type>` directive that covers the first letter of its name, and is a `Variant` when none does
([**RD-VBAL §5.2.2** Implicit Definition Directives](rd-vbal.5.2.2.implicit-definition-directives.md)).


## 5.2.3.2 Const Declarations

This section corresponds to [**MS-VBAL §5.2.3.2** Const Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/ffa99fa9-28da-4512-85eb-db376cab0711).

A constant's value is a constant expression, reduced when the module is compiled. A constant can name other constants.
A constant with no `As` clause has the type of its value.
A string comparison in the value of a constant or an `Enum` member, or in the default of an `Optional` parameter, follows the [`Option Compare`](rd-vbal.5.2.1.option-directives.md) of the module that declares it, whichever module reads the value.

|Value|Compile error|
|---|---|
|Names a variable or calls a function, or names itself, directly or through other constants|[VBC09350](../diagnostics/vbc09350.md) _Constant expression required_|
|`Nothing`|[VBC09351](../diagnostics/vbc09351.md) _Invalid data type for constant_|
|Outside the range of its type, or an operation that overflows|[VBC09352](../diagnostics/vbc09352.md) _Overflow_|
|Divides by zero|[VBC09353](../diagnostics/vbc09353.md) _Division by zero_|

`Len` and `LenB` are described in [§5.2.3.1.3](#52313-array-dimensions-and-bounds).

### Declaration order

A constant expression names only the constants and `Enum` members declared above it, or in another module, as **MS-VBA** has it (recorded in Excel). On one line, above means before. The error is at the name, whether or not anything reads the constant. The modules of one file ([§5.1](rd-vbal.5.1.module-body-structure.md)) are each other's other modules. A branch that an `#If` excludes declares nothing that is checked.

|Where|What it names|Compile error|
|---|---|---|
|The value of a module's `Const` or of an `Enum` member, a bound of a module's array or of a `Type`'s field, the length of a `String * K` at module level|Itself, or a `Const` or `Enum` member further down in the module, by its name or through its `Enum` (`E.B1`)|[VBC09350](../diagnostics/vbc09350.md) _Constant expression required_|
|The value of a procedure's `Const`, a bound of a procedure's array|A `Const` further down in the procedure whose name no constant outside the procedure has, under `Option Explicit`|[VBC09302](../diagnostics/vbc09302.md) _Variable not defined_|
|The same|The same, without `Option Explicit`|`VBC09350` _Constant expression required_|
|The value of an `Enum` member|A function or a variable of the project, in any module, a `Declare` function included|`VBC09350` _Constant expression required_|
|The length of a `String * K` of a procedure|A `Const` further down in the procedure|As a bound of a procedure's array, above|

**RD-VBA differs from MS-VBA:** for an `Enum` member that calls a function of its own module, MS-VBA reports _Circular dependencies between modules_; RD-VBA reports `VBC09350`.

An `Enum` member's value is reduced when the module is compiled, as a `Const`'s is, with the same errors: `A = vbCrLf` is [VBC09310](../diagnostics/vbc09310.md) _Type mismatch_, and `A = 1 \ 0` is [VBC09353](../diagnostics/vbc09353.md) _Division by zero_.

> [!NOTE]
> **Not implemented.** Two cases MS-VBA refuses are accepted: a later constant named through its own module (`Program.K` in `Program`), and a local `Const` declared after its procedure has used a constant of the same name from outside it.


## 5.2.3.3 User Defined Type Declarations

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.3.3** User Defined Type Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/a5fe374b-eddf-4808-9e73-477914940dba).

**MS-VBAL §5.2.3.3** uses the same accessibility wording as
[**MS-VBAL §5.2.3.4** Enum Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/da1d4885-946f-4937-9487-488143b97f08):
a user-defined type is accessible within the enclosing project, or within the enclosing module.

A public user-defined type declared in a class module reaches the project scope. A class module's other members
need an instance to be reached through, but a declared type needs none ([**RD-VBAL §5.2.3.4** Enum Declarations](#5234-enum-declarations)).

The _data type_ of a UDT value is defined by the UDT declaration of its _declared type_
([**RD-VBAL §2.5.2.1.3** User-Defined Type (UDT) Values](rd-vbal.2.5.2.1.3.udt-values.md)).


## 5.2.3.4 Enum Declarations

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.3.4** Enum Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/da1d4885-946f-4937-9487-488143b97f08).

**MS-VBAL §5.2.3.4** states that "the Enum type *and its Enum members* are accessible within the enclosing project"
/ "within the enclosing module".

An `Enum`'s members are lexically scoped like the Enum type itself: accessible within the enclosing project, or
within the enclosing module.

|Aspect|Enum member|
|---|---|
|Access modifier|An Enum member has no access modifier of its own.|
|Visibility|An Enum member takes its visibility from its Enum's own access modifier.|
|Symbol parent|An enum constant (Enum member) symbol parents to its Enum rather than to a scope.|
|Scope placement|[ScopeTreeBuilder](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.ScopeTreeBuilder.html) resolves an Enum member's scope placement through its Enum ([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)).|

Because Enum members are placed through their Enum, an Enum member such as `vbSunday` is a name on its own,
resolvable without qualification.

A member with no value is one more than the member before it, and the first is `0` (**MS-VBAL §5.2.3.4**). A member in a dead branch of an `#If` is not part
of the `Enum` (**MS-VBAL §3.4**): the count goes from the live member before, and `E.B1`, where `B1` is declared in dead branches only, is
[VBC09316](../diagnostics/vbc09316.md) _Method or data member not found_.

A public `Enum` declared in a class module reaches the project scope. A class module's other members need an
instance to be reached through, but a declared type (an Enum or a user-defined type) needs none.

**MS-VBAL §5.2.3.4**: "When an enum name (possibly qualified by a project) appears in an `<as-type>` clause of any
declaration, the meaning is the same as if the enum name was replaced with the declared type Long." A variable, a
field, a parameter or a function's result declared as an `Enum` - of the enclosing module, of another module
(`As Mod2.Colour`), of a class module, or of a library - holds a `Long`: 0 until it is assigned, and a value assigned to
it is let-coerced to `Long` (`c = 1.7` stores 2). The type is `VBEnumType`, whose value is a `Long`. An `Enum` symbol
carries its type, with its members, whether a library or the workspace declares it: the environment host reads an
`Enum` of the workspace with its type (`SymbolDescriptorReader`). A member's value is read from its own symbol, not from
the type. The host declares the types of every module before it binds any declaration, so a declaration can name an `Enum` of a module
defined after its own.

Since an `Enum`'s name means the declared type `Long`, an `Enum` and `Long`, or two `Enum`s, of the workspace or of a
library, are the same declared type where these match two declared types (`VBEnumType.AsDeclaredType`: `Long` for
an `Enum`, any other type itself):

|Where|What is matched|
|---|---|
|An event handler ([**RD-VBAL §5.3.1.8**](rd-vbal.5.3.1.8.event-handler-declarations.md))|Each parameter and the event's.|
|An implemented name declaration ([**RD-VBAL §5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md))|Each parameter, the result, or what a property carries, and the interface member's.|
|A `ByRef` argument of a call ([**RD-VBAL §5.3.1.11**](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)) or of a `RaiseEvent` ([**RD-VBAL §5.4.2.20**](rd-vbal.5.4.2.20.raiseevent-statement.md))|The parameter and the variable it is given, which it is bound to rather than given a copy of.|

An `Integer` and a `Long` are not the same declared type, and only the type itself is mapped, not an array's element
type (below). A record stores a field of an `Enum` as the `Long` it holds, four bytes: in memory, which `LSet`
between records copies ([**RD-VBAL §5.4.3.6**](rd-vbal.5.4.3.6.lset-statement.md)), and in a file, which `Put`
writes and `Get` reads ([**RD-VBAL §5.4.5.11**](rd-vbal.5.4.5.11.put-statement.md)).

A variable declared as an `Enum` has no members: `c.cRed` is [VBC09354](../diagnostics/vbc09354.md) _Invalid qualifier_.

An array of an `Enum` given to an array parameter, an event's included, or to a `Property Let` that takes an array:

|Given|To|Result|
|---|---|---|
|An array of an `Enum`, early bound|An array of `Long`: a `ByRef` parameter, a `Property Let`|Refused when the module loads, as in MS-VBA.|
|An array of an `Enum`, a variable or a record's field|A `Declare`'s array of `Long`|Refused when the module loads, as in MS-VBA.|
|An array of an `Enum`, by `RaiseEvent`|An event's array of `Long`|Refused when the module loads, as in MS-VBA.|
|An array of `Long`, by `RaiseEvent`|An event's array of an `Enum`|Refused when the module loads. Not recorded in Excel.|
|An array of an `Enum`, a variable or a record's field, late bound|An array of `Long`|The array itself is given, as in MS-VBA.|
|An array of one `Enum`, a variable or a record's field|An array of another `Enum`|The array itself is given, as in MS-VBA.|
|What a function returns, or a field of the record it returns|An array of another `Enum`; late bound, an array of `Long`|Its elements are given, as in MS-VBA.|
|The value of a `Property Let`|An array of another `Enum`|Its elements are given, as in MS-VBA.|
|An array of `Long`, early bound|An array of an `Enum`|Refused when the module loads, as in MS-VBA.|
|An array of `Long`, a variable or a record's field, late bound|An array of an `Enum`|The array itself is given, as in MS-VBA.|
|A `Variant` that holds an array of an `Enum`, late bound|An array of `Long`, or of another `Enum`|Error 13, as in MS-VBA.|


## 5.2.3.5 External Procedure Declaration

This section corresponds to [**MS-VBAL §5.2.3.5** External Procedure Declaration](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/75679e90-7e14-420d-af11-f83ffaf60418).

An `Alias` that starts with `#` names the function by its ordinal, from 0 to 32767 (**MS-VBAL §5.2.3.5**).

A `String` variable given to a `ByVal String` parameter takes what the function writes in it
([**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)).

**RD-VBA differs from MS-VBAL:** the variable takes it in parentheses too, however many. **MS-VBAL §5.6.6** makes `(s)` a value, which nothing writes to;
**MS-VBA** gives `s` what the function wrote (observed in Excel), and so does RD-VBA. [RDC11059](../diagnostics/rdc11059.md) is reported on the parentheses,
and [RDC11060](../diagnostics/rdc11060.md) on the parameter.

```vb
Private Declare PtrSafe Function GetWindowsDirectoryA Lib "kernel32" (ByVal Buffer As String, ByVal Size As Long) As Long

Dim s As String * 260
GetWindowsDirectoryA s, 260          ' s takes the path
GetWindowsDirectoryA (s), 260        ' so it does here, and with ((s))
GetWindowsDirectoryA s & "", 260     ' s keeps what it held
```

This is so of that parameter only. A `Long` in parentheses given to a `ByRef` or an `As Any` parameter is a value (observed in Excel).

**RD-VBA differs from MS-VBA:** a `Variant` written `ByVal` for an `As Any` parameter (`F ByVal v`) gives the library its value. **MS-VBA** gives it the first bytes
of the `Variant`, which hold its type number: 3 for a `Long` (observed in Excel). `CLng(v)`, `CLngPtr(v)` or `CStr(v)`, whichever fits, gives the value in both.
[RDC11061](../diagnostics/rdc11061.md) is reported on the argument.

> [!NOTE]
> **Not implemented.** An array is not passed to a native procedure: a `Declare` with an array parameter (for example `Ptr() As Any`) is refused with error 48 before any argument is evaluated, since RDCore holds no `SAFEARRAY` to hand over. The one exception is [`ArrPtr`](rd-vbal.6.1.2.13.hidden-module.md#arrptr), which RD-VBA answers itself. An array element passed `ByRef` to an `As Any` parameter is passed.

Any other argument that can't be passed to a library function, such as an object other than `Nothing`, and a function declared to return an object, an array or a user-defined type, raise [`VBR50004`](../diagnostics/vbr50004.md): the function isn't called. When a call can't be made as it is declared, with its arguments, it raises [`VBR00048`](../diagnostics/vbr00048.md).

A `Variant` given to an `As Any` parameter with `ByVal` neither in the call nor in the declaration is passed as the address of a `VARIANT`, as `VarPtr` gives it: 24 bytes where pointers are 64 bits and 16 where they are 32, with the type in the first two bytes and the data 8 bytes in. The function is given a copy. The variable takes what the function left there when that differs from what it was given, and is not assigned otherwise.

- A `String` in the copy is a string of its own, whose pointer is good for the length of the call. A function that replaces or moves that pointer leaves the string unfreed.
- When the function leaves a value RD-VBA has no `Variant` of (an object, an array, or a type the language does not have), the variable keeps the value it had and the call raises error 5, _Invalid procedure call or argument_. The other arguments take what the function left in them.
- A `ByRef` parameter declared `Variant`, or an element of a `ParamArray`, that refers to a variable of another type is passed as a `VARIANT` that holds the variable's value. What the function writes there is not written to the variable. An array, a user-defined type and a fixed-length `String` are excepted.

> [!NOTE]
> **Not implemented.** A `Variant` that holds an array, a user-defined type or an object other than `Nothing` is not passed to an `As Any` parameter as a `VARIANT`: the call raises [`VBR50004`](../diagnostics/vbr50004.md) and the function is not called. An element of an array of `Variant`s is passed as that one `VARIANT`: the elements after it are not passed with it.

An argument passed by value to an `As Any` parameter, written `ByVal` in the call or in the declaration, is passed as the value it is, and a `Variant` as the value it holds:

|Value|What the function is given|
|---|---|
|A `Byte`, `Integer`, `Long`, `LongLong`, `LongPtr`, `Boolean` or `Currency`|The integer it is stored as.|
|A `Single`, a `Double` or a `Date`|An integer of the same bits, where the calling convention passes an integer. A parameter declared `As Single`, `As Double` or `As Date` takes the number in a floating-point register instead, where the convention has them.|
|A `String`|The address of an ANSI copy of it; a null pointer for `vbNullString`.|
|`Empty` or `Nothing`|Zero, as wide as a pointer.|
|`Null`, a `Decimal`, an error value, an array, or an object other than `Nothing`|Nothing: the call raises [`VBR50004`](../diagnostics/vbr50004.md) and the function isn't called.|

**RD-VBA differs from MS-VBA:** for an object variable written `ByVal` in the call, MS-VBA gives the function the address of the variable itself, the place that holds the object's pointer, so the number isn't zero even when the variable is `Nothing` (observed in Excel, 64-bit). RD-VBA gives zero for `Nothing` and raises error 50004 for any other object.

A `Declare`d function runs in the external host, or in the process that runs the program when the execution policy trusts its library and the program's code and its `Declare`s allow it
([**RD-VBAL §2.3.4** Trusted libraries](rd-vbal.2.3.4.external-host.md#trusted-libraries)).

> [!IMPORTANT]
> **A trusted library runs inside RDCore's own process.** If one of its functions crashes, or is declared wrongly, the whole run ends at once, as it does in VBA and VB6. Your code cannot trap it, and anything the program has not saved is lost. In VS Code, the debugging session ends and the environment host starts again. Trust only a library whose declarations you know are correct.

## 5.2.3.6 Circular Module Dependencies

This section corresponds to [**MS-VBAL §5.2.3.6** Circular Module Dependencies](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/4e4256bb-0f8c-4a7e-8355-a0c8e25e37bd).

> [!NOTE]
> Reserved. This section has no content yet.

## How many names a module declares

A module declares at most 10,000 names at module level: variables, constants, procedures, properties (once each, whatever their accessors), `Declare`
statements, enumerations and user-defined types, all together. The 10,001st is [`VBC09380`](../diagnostics/vbc09380.md) _Out of memory_, at its declaration.

> [!NOTE]
> MS-VBAL sets no limit. MS-VBA compiles a module of 10,800 such names, and not one of 11,000, whatever their kind or the length of their names, and reports
> "Out of memory" (recorded in Excel). RD-VBA's cap is 10,000, below that, so that a module RD-VBA compiles is one MS-VBA compiles; the
> message is MS-VBA's. How many lines a module has is not limited.
