# 2.4.4 Deferred Types

A _deferred type_ is a type that no statement declares, inferred from how the code uses what has it. The types the code gives it are its _candidates_.
Deferred types are an RD-VBA addition, a language core extension for tooling
([**RD-VBAL §1.1.2** Language Core Extensions](rd-vbal.1.1.2.language-core-extensions.md)).

An inferred type is never a declaration. The runtime never reads one: a variable keeps its declared type, and a member of an `Object` or a `Variant`
stays late-bound when the code runs. Inference is a property of the model, and no option turns it on or off.

The language core states what it infers as facts of a procedure's semantic model, and hover, completion and code actions read them
([**RD-VBAL §2.0.2** Client-Server Capabilities](rd-vbal.2.0.2.client-server-capabilities.md)).

---
## The Model

|Type|What it is|
|---|---|
|[`IVBInferableType`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.Complex.IVBInferableType.html)|A type inferred from the code: its `CandidateTypes`.|
|[`IVBDeferrableTypeMember`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.Complex.IVBDeferrableTypeMember.html)|A member no statement declares: its candidates are the types of its value.|
|[`VBDeferredType`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.Complex.VBDeferredType.html)|A type of a module no statement declares, with the `Members` the code uses of it. It is hidden.|
|[`VBDeferredTypeMemberSymbol`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBProject.VBDeferredTypeMemberSymbol.html)|A member of a deferred type: its type is [`VBUnknownType`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.VBUnknownType.html), and its candidates are the types the code gives its value.|

### Candidates

[`IVBInferableTypeExtensions`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.Complex.IVBInferableTypeExtensions.html)
adds and resolves candidates:

- `MergeCandidate` adds a candidate as it is: an `Integer` stays an `Integer`. The candidates of another inferable type are merged in, rather than that
  type itself. A class that no module declares is added as itself.
- `Resolve` picks one type:

|Candidates|Resolve to|
|---|---|
|None|`null`.|
|One|That one.|
|Several, each `Double`, `Single`, `Long`, `Integer` or `Byte`|The widest of them.|
|Several, each `Object` or a class|`Object`.|
|Any other mix|`Variant`. `Boolean`, `String`, `Date`, `Currency`, `Decimal`, `LongLong`, a record and an `Enum` resolve to themselves only alone.|

A `Boolean` is never widened to a number, which would change the value the code gives it.

---
## 2.4.4.1 VBDeferredModuleType

[`VBDeferredModuleType`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.Complex.VBDeferredModuleType.html) is a standard
module that no module declares, inferred from the procedures the code calls of it.

---
## 2.4.4.2 VBDeferredClassType

[`VBDeferredClassType`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.Complex.VBDeferredClassType.html) is a class that
no class module declares, inferred from the members the code accesses on its objects. A variable of it holds an object reference and is `Nothing` until
it is set, as a variable of a declared class is.

A deferred class has no default instance. Only a `VB_PredeclaredId` attribute set to `True` gives a class one
([**RD-VBAL §3.1.1** Attributes](rd-vbal.3.1.1.attributes.md), [**RD-VBAL §5.2.4** Class Module Declarations](rd-vbal.5.2.4.class-module-declarations.md)).

---
## 2.4.4.3 What the Language Core Infers

Each fact is on a procedure's [`ProcedureSemanticModel`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.ProcedureSemanticModel.html),
or on a declaration's [`DeclarationFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.DeclarationFact.html), and travels
in [`SemanticsPayload`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Platform.Protocol.SemanticsPayload.html).

|Fact|Where|Of|
|---|---|---|
|The subtypes of a `Variant` local at a read|`ProcedureSemanticModel.VariantReads` ([`VariantReadFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Flow.VariantReadFact.html))|Each read of a `Variant` automatic local.|
|The subtypes its writes give a `Variant` local|`DeclarationFact.AssignedSubtypes`|A `Variant` local; `null` for any other declaration.|
|A name nothing declares|`ProcedureSemanticModel.DeferredSymbols` ([`DeferredSymbolFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.DeferredSymbolFact.html))|Each such name of the procedure.|
|A member no declared type has|`ProcedureSemanticModel.DeferredMembers` ([`DeferredMemberFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.DeferredMemberFact.html))|Each member accessed late-bound, or not found.|

Undeclared names and late-bound members are stated in a procedure that has compile errors too, and their candidates come from the declared types of the
static pass only.

### Variant Subtypes

[`VariantSubtypes`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Flow.VariantSubtypes.html) lists the subtypes a `Variant`
may hold, by name, and says whether the list is complete. `OnlySubtype` is the subtype of a complete list of one. `Resolve` is the type a declaration can
state for a complete list, by the rules of `IVBInferableTypeExtensions.Resolve` above; it gives none for `Variant`, and for `Empty` or `Null` alone.

- A read has the subtypes of the values that reach it along the code paths, the variable's initial `Empty` included, whatever order the branches are
  written in: after `If c Then v = 1 Else v = "a"`, a read of `v` is `Integer` or `String`.
- A write has the subtype of its value. When the value is a `Variant`, that is what it is made of: a copy of another variable, an element of an array or a
  member of a `Type`, texts joined by `+` or `&`, or a library function such as `Trim`, `IIf` or `Split`.
- A loop's control variable, an argument passed by reference, a file statement's input, the default member of an object assigned without `Set`, any other
  operator over `Variant` values and any other call give a subtype that is not known. The list is incomplete.
- A `Private` variable of the module is written by the module's code alone, and a `Static` variable by its procedure alone: at the start of a procedure, and
  after a statement that may run code of the project, it has its initial `Empty` or a subtype that one of those writes gives it. The value of another module
  variable is not known there. In a module with a procedure the static pass did not see whole, the value of no module or `Static` variable is known there.
- A write that no path reaches, such as one after a `GoTo`, reaches no read.
- The paths include those of `Resume` and of `GoSub`. Nothing is stated for a procedure with a jump to a label that does not exist, or with an
  expression the static pass could not see. An empty list says nothing about the reads.

### Undeclared Names

A name nothing declares is a **VBC09302** _Variable not defined_ error under `Option Explicit`, reported once per name in a procedure, at its first use.
Without `Option Explicit`, it is an implicitly-defined `Variant` local (**MS-VBAL §5.6.10**); see
[**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md). Either way, the `DeferredSymbolFact` states:

- the name, where it is first used, and every use ([`DeferredUseFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.DeferredUseFact.html)),
  of kind `Read`, `Let`, `Set`, `Call` or `MemberAccess`;
- its candidates: the value a `Let` or a `Set` assigns, the class a `Set` makes with `New`, a `For` loop's start value, the variable a read is assigned
  to, and the parameter it is passed to. A call states the declared type of each of its arguments;
- the type they resolve to.

### Late-Bound Members

A `DeferredMemberFact` states a member accessed on a receiver that is a name: a variable declared `Object` or `Variant`, a name nothing declares, a
variable of a class of the project that declares no member of that name (**MS-VBAL §5.6.12**), or a variable declared as a type nothing declares
(**VBC09311** _User-defined type not defined_), whose declared type is the name its `As` clause writes. It holds the receiver's name and declared type, the
member's name, every access (its value read, a value assigned to it, a call with its argument types, or a member of what it returns), and the candidates
of its value with the type they resolve to. What a `With` block's target or another member gives is not a receiver. Completion offers each member the
procedure accesses on the receiver after the receiver's dot, marked inferred.

In the code of a class module, `Me` is a receiver too (**MS-VBAL §5.6.11**): its declared type is the class, and a member the class does not declare
is stated on it, which _Generate From Use_ writes `Public` in that class (`Me.Stack 3`). `Me` reaches the `Public` members only,
so a member the class declares `Private` under the name is not written again.

### Candidate Classes

The classes an `Object` or a `Variant` may hold come from what the project's code `Set`s it to (`ObjectClassInference`), by bindings only:

|Inferred|Classes|
|---|---|
|A variable, a field, a name nothing declares|Every class its `Set` statements give it, in any module for a `Public` one.|
|A function|The classes of its `Set` statements of its own name, when every one of them gives a class.|
|A parameter|The classes its procedure `Set`s it to, and the class every call of its procedure passes it, when they all pass the same one.|
|A value|The class `New` makes, or the class `CreateObject` creates by its programmatic identifier ([`ObjectCreationFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.ObjectCreationFact.html)), the target of a `With` block included.|

[`ILibrarySource.TryGetByProgId`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Libraries.ILibrarySource.html) finds the class
an identifier names: first in the library its first part names, then in every other described library (`VBScript.RegExp` is a class of
`VBScript_RegExp_55`). [`ProgIds.Matches`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Libraries.ProgIds.html) matches
an identifier without regard to case, and one that names no version with a class whose identifier names one (`DAO.DBEngine` for `DAO.DBEngine.120`).
A class of a library the project does not reference is read from the library's description, and is never a name the code can use.

---
## 2.4.4.4 Materializing a Deferred Type

The fixes of three diagnostics write the type the code gives a declaration, when stating it changes nothing the program does:

|Diagnostic|The fix declares|Otherwise|
|---|---|---|
|**RDC00106** _Implicit Variant declaration_, on a local|The type its writes resolve to, a class included (`Dim x As Long`, `Dim c As Collection`).|`As Variant`.|
|**RDC00117** _Implicit constant type_|The type of its value, when that is a literal or a negated number literal (`Const C As Long = 40000`).|No fix.|
|**RDC00128** _Undeclared variable_|Its type character's type, or its `Def`_Type_ directive's; else the type its writes and uses resolve to.|`As Variant`.|

A local is declared as the type its writes resolve to only when:

- the subtype of every write is known;
- no read can find its initial value, which a `Variant` holds as `Empty` and no other type does;
- it is an automatic local: a `Static` local, a field and a parameter are declared `As Variant`.

A `Boolean` with a number resolves to `Variant` (see [Candidates](#candidates)), so `x = True` then `x = 1` is declared `As Variant`. A code action
raises no new diagnostic: while **RDC00201** _Integer data type_ is enabled, a local that resolves to `Integer` is declared `As Variant`, and a constant
of an `Integer` value has no fix.

---
## 2.4.4.5 Declaring an Object as Its Class

The refactoring _Declare As Class_ (`refactor.rewrite.declareAsClass`) declares a local `As Object` or `As Variant` as the one class the code `Set`s it
to, written with the name of its library: `Dim d As Scripting.Dictionary`. A class of the project is written with its name. Asked on a `CreateObject`
call that **RDC00311** _Early binding opportunity_ reports, it also writes the call as `New Scripting.Dictionary`; it is that diagnostic's preferred fix.

It is offered on the local's declaration, or on the call, when every `Set` of the local gives an object of one class or `Nothing`. It is refused, with
the line that says why, when:

|Situation|Why|
|---|---|
|The `Set` statements give objects of two classes, or one of no known class.|The local may hold an object of another class.|
|The local is passed to a `ByRef` parameter of the project, or to a member bound when the code runs.|The procedure may `Set` it to another object.|
|The local is the control variable of a `For Each` loop.|The loop `Set`s it to each element.|
|A `Variant` is written by a statement other than `Set`, or a read can find it `Empty`.|A variable of a class holds an object or `Nothing`, and nothing else.|
|A `Variant` is `Static`, or its writes are not all known.|What it holds is not known.|

The module as the edit leaves it is compiled again: a member of the class that the code uses and the class does not have is a compile error, and refuses
the edit, as does a name that would refer to something else.

---
## 2.4.4.6 Generating From Use

The refactoring _Generate From Use_ (`refactor.rewrite.generateFromUse`) writes what the code uses and nothing declares, shaped by the way the code uses
it. It is offered on three compile errors, and on the name or the member at a position:

|On|It writes|
|---|---|
|**VBC09302** _Variable not defined_|A `Dim` before the first statement of the procedure.|
|**VBC09331** _Sub or Function not defined_|A procedure after the calling procedure, `Private` unless another module calls it too.|
|**VBC09316** _Method or data member not found_|A `Public` member of the class or the standard module of the project, after the last procedure of its module.|

The `Dim` declares the type of the name's type character, else of the `Def`_Type_ directive that covers it, else the type its uses resolve to, else
`Variant`. Each use is then written without its type character, which the `As` clause makes obsolete (**RDC00307**). A procedure is `Public` when a
standard module calls it and another module calls it too. A member is written in the standard module the code names (`Helper.Pack`), or in the class
of the object it is accessed on: the class a variable is declared as, a class reached through its default instance (`Shelf.Stack`), or the one class
of the project that the code `Set`s an `Object` or a `Variant` to objects of.

A procedure or a member takes its shape from its uses:

|Use|Shape|
|---|---|
|Every use is a call statement.|A `Sub`.|
|Its value is assigned, read, or a condition.|A `Function`.|
|A member is assigned to.|A `Property Get`, and a `Property Let` (`Property Set` for an object), of the type of the value assigned.|

A `Function` returns the type its uses resolve to, else `Object` when it is `Set` or a member of its value is accessed, else `Boolean` when it is a
condition, else `Variant`.

Each argument of the first call gives a parameter:

- its name is the variable passed, when that name breaks none of the rules of **RDC01001** _Use meaningful identifier names_, or the name of a named
  argument; else its position (`secondValue`);
- its type is the argument's type, and `Variant` when the argument's type is not known;
- it is `ByRef` when the argument is a variable the caller reads after the call, or an array or a record (`ByRef values() As Long`), and `ByVal`
  otherwise.

A generated body raises error 5, with a comment that says it is to be written. A code action raises no new diagnostic, with two exceptions: the
parameters of a stub are reported by **RDC01013** _Parameter not used_, and its `ByRef` parameters by **RDC01023** _Parameter can be passed by
value_, until the body is written, since both findings are true of a body that does not use them yet. While **RDC00201** _Integer data type_ is
enabled, an `Integer` is written `Long`; a type character or a `ByRef` argument that says `Integer` refuses the action.

It is refused, with why, when the object may be of two classes of the project (it names them), when the module is not one of the project (a module or
a class of a referenced library, or of another project: it names it), and when the last procedure of the module is in a branch of an `#If` block.
Every module the edit changes is compiled again, and so is every module that writes the name of the procedure or the member it writes, since a
`Public` member of a standard module is global: a compile error it did not have refuses the edit, as does a name that would refer to something else,
in the project or in a project of the workspace that references it. A local that a module without `Option Explicit` uses
undeclared is the fix of **RDC00128** instead.

### A Module From Its Uses

A name that nothing declares and that the code uses as a module is offered the modules that serve every use of it in the project, and in each project of
the workspace that references the project. It is offered on **VBC09302** where the name qualifies a member or is a value, on **VBC09311** _User-defined
type not defined_ where it is a type, and on **RDC00128** where a module without `Option Explicit` qualifies a member with it. A member accessed on a
variable declared as the name (`c.Run`, where `Dim c As Foo`) is offered its class too. A name the code assigns or calls is not a module.

|Its uses, in every module of the project and of the projects that reference it|Offered|
|---|---|
|A qualifier of its members (`Foo.Bar`)|A standard module, and a class module with a default instance.|
|A type (`As Foo`, `New Foo`, `TypeOf x Is Foo`)|A class module.|
|A value (`Process Foo`), or a qualifier and a type|A class module with a default instance (`VB_PredeclaredId = True`).|

Each member is written from every use of it, as a member of a class of the project is. A member its uses assign is a `Public Property Get` and a
`Property Let` (a `Property Set` for an object, and a `Property Let` for an `Enum`, which is a `Long`) over the module's state, which one private record
holds:

```vb
Private Type TFoo
    Total As Long
End Type

Private this As TFoo
```

Each property reads and writes its member of `this`. A member its uses only call or read is a stub.

A `!` access (`Foo!Key`, or `d!Key` of a variable declared `As Foo`) calls the default member with the name after the `!` as a `String`
([**RD-VBAL §5.6.14** Dictionary Access Expressions](rd-vbal.5.6.14.dictionary-access-expressions.md)). The module's default member is then
`Item`, written last: a `Public Property Get Item(ByVal key As String)` with `Attribute Item.VB_UserMemId = 0`, of the type the accesses resolve to,
and a `Property Let` when an access is assigned, or a `Property Set` of an object when one is `Set`, as for any member its uses assign. A use that
writes `Item` out is a use of the same member. **RDC00123** _Bang notation_ reports each `!` access of the user's code;
the edit adds none.

A class that a project referencing the module's project uses is exposed to it (`VB_Exposed = True`), and is not creatable from it
(`VB_Creatable = False`): a referencing project uses its default instance, a variable of it, and the objects the class's own project makes. A
class no other project uses is private. A type written with the project's name (`As ProjA.Foo`, `New ProjA.Foo`, `TypeOf x Is ProjA.Foo`) is the
module's too; a default instance written with it (`ProjA.Foo.Reset`) is not read as a use of the module. MS-VBA gives a referencing project
the default instance of an exposed class, and refuses it `New` of the class ([Tests](#tests)).

The edit creates the file in the folder of the document the action is asked in, named as the module (`Foo.bas`, `Foo.cls`), and writes in it the
header the VBE exports, `Option Explicit`, the record and its variable, then the members in the order of their first use. The client tells the server it
created the file (`workspace/didCreateFiles`), which adds the module to the project file. A client that does not say it does is offered the action
disabled.

|Refused when|Why|
|---|---|
|A class implements the name (`Implements Foo`).|The members an interface needs are not read from its uses.|
|A member is assigned with an index, or assigned a `Type`, or called with an argument left out.|The member cannot be written from its uses.|
|A use writes `Item` out with other than one `String` argument, and a `!` access calls it.|A `!` access passes the default member one `String`.|
|A project that references the module's project makes an object of the class with `New`.|No VBA class is creatable from another project.|
|The folder has a file of the module's name.|The edit does not create a file over another.|
|The name is longer than 31 characters.|A module name is at most 31 characters.|

The project is compiled again with the module: the module raises no compile error, a module that writes its name or a name it declares raises none it
did not, and every name of the project refers to what it did, but for a name that referred to nothing. Each project that references it is compiled
again with the project as the edit leaves it, and is held to the same. The members of a standard module are global, so a member named as a function
another module calls (`Foo.Left` beside `Left(s, 1)`) refuses the standard module; a class with a default instance serves it. They are global to a
referencing project too, ahead of the projects it references after the module's: its call of another project's `Bar`, or a `Bar 1` that called nothing,
refuses a standard module with a `Bar()`.

---
## Implementation

|Type or member|Role|
|---|---|
|`VariantSubtypeAnalysis`|The subtypes of each `Variant` local, at each read and over its writes.|
|`DeferredSymbolAnalysis`|The facts of the names nothing declares, and **VBC09302** once per name.|
|`DeferredMemberAnalysis`|The facts of the members no declared type has.|
|`DeferredUses`|What the statements do with each name and member access, and the candidates each use gives.|
|`ObjectClassInference`|The classes an `Object` or a `Variant` may hold, from the project's `Set` statements.|
|`NameCandidates`|What a hover says a name may hold ([**RD-VBAL §2.0.2**](rd-vbal.2.0.2.client-server-capabilities.md#textdocumenthover)).|
|`MaterializedTypes`|The type the fixes of **RDC00106** and **RDC00128** declare a local as.|
|`DeclareAsClassPlanner`|The class a local is declared as, the edits, or why it is refused.|
|`DeclareAsClassService`|The refactoring, verified on the module the edits leave.|
|`GenerateFromUsePlanner`|What a use generates, its shape, its parameters, the edits, or why it is refused; the modules a name's uses take, and their text.|
|`InstanceState`|The record that holds a module's state, and the properties over it, which Encapsulate Field writes too.|
|`GenerateFromUseService`|The refactoring, verified on every module the edits leave, and on the project with the module it creates.|

---
## Tests

|Rule|Tests|
|---|---|
|A `Variant` local's subtypes at each read and over its writes|`VariantReadSubtypeTests`|
|The uses and candidates of a name nothing declares; **VBC09302** once per name|`DeferredSymbolFactTests`|
|The accesses and candidates of a late-bound member|`DeferredMemberFactTests`|
|The class `CreateObject` creates, by its programmatic identifier|`ObjectCreationFactTests`|
|What a hover says a name may hold|`CandidateHoverTests`|
|The members of the inferred classes, marked inferred|`CompletionServiceTests`|
|The members the procedure accesses on the receiver, marked inferred; none of another receiver|`CompletionServiceTests`|
|The type the fixes of **RDC00106** and **RDC00117** declare|`MaterializedTypeFixTests`|
|The type the fix of **RDC00128** declares|`UndeclaredVariableAnalyzerTests`|
|Declare As Class: each offer runs the same program and raises no new diagnostic; each refusal and where|`DeclareAsClassServiceTests`|
|Generate From Use: each shape compiles and raises nothing new but **RDC01013** and **RDC01023**; each refusal|`GenerateFromUseServiceTests`|
|Generate From Use, a module: the kinds each use is offered, the module created compiles and runs; each refusal|`GenerateFromUseServiceTests`|
|Generate From Use, referencing projects: exposed, not creatable, run; `New`, a name rebound or a new compile error refused|`GenerateFromUseProjectsTests`|

A referencing project's uses match MS-VBA: Excel compiles and runs a default instance of an exposed class, qualified with its project or not, as a
qualifier and as a value, and refuses `New` of the class (_Invalid use of New keyword_).
