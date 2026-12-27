# 5.2.1 Option Directives

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.1** Option Directives](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/049088bd-acb7-4e33-a875-ab17a891ccda).

_Directives_ include the `Option` statements
([**RD-VBAL §3.1** Attributes and Directives](rd-vbal.3.1.attributes-directives.md)):

|Directive|Description|
|---|---|
|`Option Compare`|Determines the comparison mode for string comparisons (§5.2.1.1).|
|`Option Base`|Determines the base (0 or 1) of implicitly-sized arrays (§5.2.1.2).|
|`Option Explicit`|Implicit declarations become compile-time errors (§5.2.1.3).|
|`Option Private Module`|Determines the _accessibility_ of a module (§5.2.1.4).|

A module states each directive at most once, whatever its value: `Option Base 1` after `Option Base 0` states `Option Base` twice. Each statement
after the first is a **VBC09387** _Duplicate Option statement_ compile-time error ([VBC09387](../diagnostics/vbc09387.md)), and the module does not load.
A directive stated in each branch of an `#If` block is stated once.

A directive in a branch that is not live is not part of the module (**MS-VBAL §3.4**): `Option Base`, `Option Compare`, `Option Explicit` and
`Option Private Module` written there have no effect.

A module's [LexicalScope](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.LexicalScope.html) carries its
[ModuleDirectives](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.ModuleDirectives.html)
([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)):

|Member|Description|
|---|---|
|`Explicit`|Whether the module declares `Option Explicit`.|
|`Compare`|The module's `Option Compare` mode.|
|`Strict`|Reserved for RD-VBA's `'@OptionStrict` annotation. No symbol provider sets it, so it is always `false`, and nothing reads it.|

`ModuleDirectives` is reachable from any scope nested under the module, via
`LexicalScope.EnclosingModuleDirectives()`.

A class module's directives govern its code as a standard module's do: `Option Explicit` makes an undeclared name in
the class a compile error, which keeps the class from loading; `Option Compare` is how its relational operators
compare `String` values, whatever the mode of the module that calls it; and `Option Base` is the lower bound its
arrays take when they state none. The host finds the module by its name among the session's modules
([ISessionSymbols](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.ISessionSymbols.html)`.TryGetModule`), both when it
gives the module's symbol its directives and when a new activation takes its frame's directives from the module its
procedure is declared in. This is a lookup of the modules themselves, not a binding of the name: in code, the name of a
class with a default instance is that instance, and a class module's name is no value at all
([**RD-VBAL §5.6.4** Expression Binding Contexts](rd-vbal.5.6.4.expression-binding-contexts.md)). The lookup ignores
case, and a module of the project comes before a library's of the same name.


## 5.2.1.1 Option Compare Directive

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.1.1** Option Compare Directive](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/801de7da-232b-46dd-9695-21167620e078).

The `Option Compare` directive determines the comparison mode for string comparisons: `Text` or `Binary`. The
comparison mode may instead be a _host-defined token_, which dynamically configures the comparison mode.


## 5.2.1.2 Option Base Directive

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.1.2** Option Base Directive](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/a4d229ea-e66e-4e3d-bd17-7d7cf2ac9290).

The `Option Base` directive determines the base (0 or 1) of implicitly-sized arrays. Another whole
number, such as `Option Base 2`, is a syntax error (`VBC00001`, _Expected: 0 or 1_).

The _lower bound_ of an _uninitialized array value_ depends on the value of the `Option Base` directive
([**RD-VBAL §2.5.2.1.2** Array Values](rd-vbal.2.5.2.1.2.array-values.md)):

|`Option Base`|Lower bound|
|---|---|
|Not specified (the default)|`0`|
|`Option Base 1`|`1`|

Resolving an omitted array lower bound against `Option Base` is the concern of the semantic pass that materializes
the array value, not of the declaration pass
([**RD-VBAL §2.4.1** Intrinsic Types](rd-vbal.2.4.1.intrinsic-types.md)).

> [!IMPORTANT]
> MS-VBAL says the directive sets the default lower bound "of all array dimensions" of the module, but MS-VBA does not apply it to an
> array field of a user-defined type, which starts at `0` regardless; RD-VBA does what MS-VBA does. Under `Option Base 1`, a field
> `Values(4) As Long` of a `Type` is `0 To 4`, and a `Dim Values(4) As Long` beside it is `1 To 4`.


## 5.2.1.3 Option Explicit Directive

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.1.3** Option Explicit Directive](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/e9253cf2-5139-4abd-8c1d-eaf390805cb8).

Under the `Option Explicit` directive, implicit declarations become compile-time errors.

Whether the enclosing module declares `Option Explicit` is the module-level fact a static semantics rule needs
([**RD-VBAL §5.0** Semantics](rd-vbal.5.0.semantics.md), §5.0.1). The static-semantics layer consumes
`ModuleDirectives` to decide what an _unresolved_ simple name is
([**RD-VBAL §5.6.10** Simple Name Expressions](rd-vbal.5.6.10.simple-name-expressions.md)):

|Module declares `Option Explicit`|An unresolved simple name is|
|---|---|
|No|A deferred [VBUnknownType](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.VBUnknownType.html).|
|Yes|A **VBC09302** _Variable not defined_ compile-time error: an `Error` carrying `VariableNotDefined` (`VBCompileErrorId`).|

An implicit declaration by an unqualified `ReDim` target is legal under `Option Explicit`
([**RD-VBAL §5.4.3.3** ReDim Statement](rd-vbal.5.4.3.3.redim-statement.md)).


## 5.2.1.4 Option Private Directive

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.1.4** Option Private Directive](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/41e5d997-61bf-4b9b-b62d-661a33578927).

The `Option Private Module` directive determines the _accessibility_ of a module. A project that references the module's project
does not see the members of a procedural module that declares it. Within the module's project, its `Public` members stay `Public`.

A class or module block states its visibility in its header
([**RD-VBAL §5.1** Module Body Structure](rd-vbal.5.1.module-body-structure.md)).
