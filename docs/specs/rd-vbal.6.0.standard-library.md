# 6.0 Standard Library

This chapter describes the **RD-VBA** implementation of the VBA standard library,
[**MS-VBAL §6** VBA Standard Library](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/c645c903-9bd4-4849-8735-3136e867536a).

The `VBA` project consists of a set of classes, functions, `Enum` types and constants that together form VBA's
_standard library_ ([**RD-VBAL §6.1** VBA Project](rd-vbal.6.1.vba-project.md)).

The **RDCore** platform must implement the VBA standard library. The _environment host_ shall inject the standard
library's symbols into all `VBA` projects, and those symbols shall carry the appropriate _return type_ metadata.

The language core defines the interfaces for the _internal representation_ of each standard-library module
(`RDCore.Runtime.LanguageCore.StdLib.Abstract`). The environment host exposes
the symbols provided by the standard library to the _workspace_.

A session is composed from several _symbol providers_: configuration flags, AST declarations, reflected referenced
libraries, and the environment host's own runtime and standard library
([**RD-VBAL §2.3.1.2** Session Services](rd-vbal.2.3.1.2.session-services.md)).

The following standard-library topics are described with their module or class:

|Topic|Described in|
|---|---|
|The `Err` function, and the shape of the error object it returns|[**RD-VBAL §6.1.3.2** Err Class](rd-vbal.6.1.3.2.err-class.md)|
|`ErrObject.StackTrace` (RD-VBA addition)|[**RD-VBAL §6.1.3.2.2.7** StackTrace](rd-vbal.6.1.3.2.err-class.md#613227-stacktrace)|
|`Information.Erl` (RD-VBA addition)|[**RD-VBAL §6.1.2.7.1.14** Erl](rd-vbal.6.1.2.7.information.md#6127114-erl)|
|`Strings.Len` / `Strings.LenB`|[**RD-VBAL §6.1.2.11.1.22** Len / LenB](rd-vbal.6.1.2.11.strings.md#61211122-len--lenb)|
|The `$` functions of the `Strings` module, and how a name written with a type-declaration character binds one|[**RD-VBAL §6.1.2.11** Strings](rd-vbal.6.1.2.11.strings.md#string-returning-twins)|
|An omitted `Compare`, which is the calling module's `Option Compare`|[**RD-VBAL §6.1.2.11** Strings](rd-vbal.6.1.2.11.strings.md#compare-and-option-compare)|
|The VBScript RegExp 5.5 class modules|[**RD-VBAL §6.2** VBScript Regular Expressions](rd-vbal.6.2.vbscript-regexp.md)|
|Visual Basic 6.0's `App` object|[**RD-VBAL §6.3** Visual Basic 6.0 App Object](rd-vbal.6.3.vb-app-object.md)|
|The OLE Automation library's `StdFont` and `StdPicture`, and `LoadPicture`|[**RD-VBAL §6.4** OLE Automation Library](rd-vbal.6.4.ole-automation-library.md)|
|The `Screen` objects of Visual Basic 6.0 and of RDForms|[**RD-VBAL §6.5** Screen Object](rd-vbal.6.5.vb-screen-object.md)|
|The `Clipboard` object, RDForms' and Visual Basic 6.0's|[**RD-VBAL §6.6** RDForms Clipboard Object](rd-vbal.6.6.clipboard-object.md)|
|RDForms' `Units` module|[**RD-VBAL §6.7** RDForms Units Module](rd-vbal.6.7.units-module.md)|


## Standard-Library Calls

Most of the standard library declares `Variant` parameters. A standard-library member's `Variant` parameter accepts
its argument.

An argument of a standard-library call reaches the member as follows:

1. The evaluator coerces the argument to the parameter's declared type on the way in
   ([**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)).
2. The external call carries the argument as an
   [IRuntimeValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Runtime.IRuntimeValue.html): a runtime value rather than a typed
   value.
3. At external dispatch, the typed value of a `Variant` argument is taken off the runtime variant itself
   ([VBRuntimeVariantValue](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Values.Runtime.VBRuntimeVariantValue.html)), not from its
   `BoxedValue`. A `Variant`'s own `BoxedValue` unwraps all the way to the managed value
   ([**RD-VBAL §2.5.2.1.5** Variant Values](rd-vbal.2.5.2.1.5.variant-values.md)).

An argument the call leaves out is filled in before the member is reached, from the member's declaration
([**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md#standard-library-calls)).

The declared type of an argument survives external dispatch, because each intrinsic type stores its own exact
managed type: a `short` for `Integer` and an `int` for `Long`
([**RD-VBAL §2.5.2.1.1** Numeric Values](rd-vbal.2.5.2.1.1.numeric-values.md)).

Because each intrinsic stores its exact managed type, `Len` returns "the number of bytes required to store a
variable" ([**RD-VBAL §6.1.2.11.1.22** Len / LenB](rd-vbal.6.1.2.11.strings.md#61211122-len--lenb)).

### Late-Bound Calls

A member of an object of a standard-library class (`Collection`, `ErrObject`, `RegExp` and the classes of its matches) reached through an expression
declared `Object` or `Variant` is called as MS-VBA calls it late-bound, through the object's `IDispatch`, whose errors are not those of a call bound to
the member:

|Late-bound call|Error|Early-bound|
|---|---|---|
|`Null` given for a parameter, or as the value of a property, that is not a `Variant` (`r.Pattern = Null`, `e.HelpContext = Null`, `m(Null)`)|13 (Type mismatch)|94 (Invalid use of Null); the literal `Null` is a compile error ([**RD-VBAL §5.5.1.1**](rd-vbal.5.5.1.1.static-semantics.md#a-value-written-out-that-never-converts))|
|A property with no `Property Let`, assigned with no argument (`m.Count = 3`, `e.LastDllError = 1`, `mt = "x"` for a `Match`); one that returns an object has the default member of the object assigned instead|450 (Wrong number of arguments or invalid property assignment)|Compile error|
|A member with no `Property Let`, assigned with arguments (`c.Item(1) = 5`, `r.Test("a") = True`): it is invoked with them, and the default member of the object it returns is assigned; an error it raises is the assignment's (`e.Raise(5) = 1` is 5)|451 (Property let procedure not defined and property get procedure did not return an object, for what is no object)|Compile error|
|A method, or a member that takes arguments, assigned with none (`c.Count = 3`, `Collection.Count` being a function; `m.Item = 1`)|438 (Object doesn't support this property or method)|Compile error|
|A property with no `Property Set` in a `Set` (`Set m.Count = r`); a method, or a property with no argument that returns an object (`Set m(0).SubMatches = r`), is 438|450|Compile error|
|The default member of the object a variable declared `Variant` holds, assigned with arguments (`v(1) = 5`): it is not invoked to have what it returns assigned; a method, or a member given arguments it does not take, is 438|450|None|

The first row is not the standard library's alone: a member of any class, one of the project's included, gives 13 late-bound for such a `Null`, and
does not run (observed in Excel).

The object is reached late-bound through a variable, a parameter or a `With` block declared `Object` or `Variant`, and through what a late-bound call
returns: `m(0).SubMatches(Null)` is 13, `MatchCollection.Item` being declared `Object`, as the library's own type library declares it. Recorded in Excel,
as for Scripting's `Dictionary`.


## 6.0.1 Symbol Injection

The standard library is defined by declarations in two assemblies: RDCore.Runtime.LanguageCore declares its modules,
its classes and most of its enums, and RDCore.SDK declares the few enums that its own contracts use, such as
`VBCalendar` and `VBMsgBoxResult`. `StdLibSymbolReader` reads the standard library's symbols off both.

A standard-library module's members, their names, their parameters and their return types all come from the
signature an implementation has to satisfy. Each of them is stated once, in that signature. A module's constants
are its public `static readonly` fields, each declared as the value it is
([**RD-VBAL §6.1.2.2** Constants Module](rd-vbal.6.1.2.2.constants-module.md)).

Because the symbols are read off those signatures, a symbol the _workspace_ resolves cannot describe a member the
runtime does not have.

### Return Types

A standard-library declaration states its return type in its own signature:

|Declaration result type|Return type of the member|
|---|---|
|[RuntimeSemanticsEvaluationResult&lt;TValue&gt;](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Shared.RuntimeSemanticsEvaluationResult-1.html)|Stated: `TValue` names the value the member produces.|
|[RuntimeSemanticsEvaluationResult](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Shared.RuntimeSemanticsEvaluationResult.html) (non-generic)|None. This is what makes the member a `Sub`.|

### Attributes

An attribute states what a declaration's signature cannot express, and is used only where it applies.

|Attribute|Carries|
|---|---|
|`StdLibModuleAttribute`|Marks a declaration as a standard-library module, and may name it.|
|`StdLibClassAttribute`|Marks a declaration as a standard-library class, and may name it.|
|[StdLibEnumAttribute](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.StdLib.StdLibEnumAttribute.html)|Marks a declaration as a standard-library enum, and may name it. `FormShowConstants` is a name no naming convention recovers, so the attribute states it.|
|`StdLibConstantAttribute`|The name of a constant, a member of an enum or of a module ([**RD-VBAL §6.1.2.2** Constants Module](rd-vbal.6.1.2.2.constants-module.md)), that no naming convention recovers.|
|`StdLibMemberAttribute`|Any of: a member name no naming convention recovers (for example `Hex` beside `Hex$`); an accessor kind (`StdLibMemberKind`); a return type that is a _class_ or an _enum_ rather than an intrinsic type; whether the member is hidden; a `VB_UserMemId` (`0` for the default member of a class, `-4` for its enumeration member), which is what a workspace class says with `Attribute Item.VB_UserMemId = 0`.|
|`StdLibArrayAttribute`|The element type of an array parameter (`ValueArray() As Double`), which `VBResizableArrayValue` alone reads as `Variant()`. It is refused on anything but a required `ByVal` array parameter.|
|`StdLibDefaultAttribute`|The default of a typed optional parameter (`Optional Limit As Long = -1`), which C# cannot state: a `VBLongValue? = default` parameter states no default at all. It is read into a literal of the parameter's declared type, and refused on a required parameter, a `ParamArray`, an enum (whose C# default states it already), a `Variant`, and a value of the wrong type or out of its type's range.|
|`StdLibOptionCompareAttribute`|A `Compare` parameter that, left out, is the calling module's `Option Compare` rather than its declared default ([**RD-VBAL §6.1.2.11** Strings](rd-vbal.6.1.2.11.strings.md#compare-and-option-compare)). It is refused on anything but an optional `ByVal` `VbCompareMethod` parameter.|

### Naming Conventions

A standard-library name that follows a naming convention needs no attribute:

|Declaration|Standard-library name|
|---|---|
|Interface `IStdInformationModule`|Module `Information`|
|Enum `VBDayOfWeek`|Enum `VbDayOfWeek`|
|Enum member `VBSunday`|Constant `vbSunday`|
|Module field `VBCrLf`|Constant `vbCrLf`|

### No Reference, No Opt-In

Nothing references the standard library, and nothing opts into it. The standard-library modules a project gets are
the declarations that carry a marker attribute.

A project has the standard library's symbols whether or not its `.rdproj` mentions the library
([**RD-VBAL §2.2.3** ProjectFile](rd-vbal.2.2.3.projectfile.md)).

`rdcore/host/symbols/define` resolves a declared type name against the standard library's own types as well as the
intrinsic types ([**RD-VBAL §2.0.2** Client/Server Capabilities](rd-vbal.2.0.2.client-server-capabilities.md)).

### Library Name

The standard library is a project of its own, named `VBA` in every language
([StandardLibrary.LibraryName](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.StdLib.StandardLibrary.html#RDCore_SDK_Runtime_StdLib_StandardLibrary_LibraryName)): it is what a project-qualified reference to the library names
(`VBA.Strings.LenB`, `VBA.LenB`; [**MS-VBAL §5.6.12**](rd-vbal.5.6.12.member-access-expressions.md)), and what the library's members say they belong to
(`SymbolProperties.Library`).

VB6 loads the very same `VBA` library. The `VB` library of VB6 is another thing: the runtime library of its ActiveX controls (`VB.Form`, `VB.TextBox`...),
which the platform does not model.

> [!NOTE]
> **Not implemented.** The library is the same whole in every language ([SupportedLanguage](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.SupportedLanguage.html)). Where a
> language has more or fewer members than another - VB6 has `VBA`-only members the platform does not hide from it, and a BASIC has no library of its own to
> speak of - the intent is for the members to say which languages they belong to, with an attribute on the declaration, and not for the library to change
> its name.

### Pointer Width

`CLngPtr` needs the one thing a standard-library declaration cannot state: its `LongPtr` return type depends on the
pointer width. `LongPtr` is an alias of `LongLong` in a 64-bit environment and of `Long` in a 32-bit one
([**RD-VBAL §2.4.1** Intrinsic Types](rd-vbal.2.4.1.intrinsic-types.md);
[**RD-VBAL §6.1.2.3.1.10** CLngPtr](rd-vbal.6.1.2.3.conversion-module.md#6123110-clngptr)).

The pointer width belongs to the environment. The environment host passes
`StdLibSymbolProvider` the pointer width of its own
runtime profile
([RuntimeEnvironmentProfile](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.RuntimeEnvironmentProfile.html)).
