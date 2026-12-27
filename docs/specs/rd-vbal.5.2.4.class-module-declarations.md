# 5.2.4 Class Module Declarations

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.4** Class Module Declarations](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/6b025f78-471c-43bc-9d77-79dac281a6f3).

Class modules defined in _workspace source code_ have no means to _inherit_ another class module in the
_Object-Oriented Programming_ sense of inheritance
([**RD-VBAL §2.4.2** Non-intrinsic Types](rd-vbal.2.4.2.non-intrinsic-types.md)).

`Implements`, `Event` and `WithEvents` are written in a class module. In a standard module each is
[VBC09384](../diagnostics/vbc09384.md) _Only valid in object module_.

A public `Enum` and a public user-defined type declared in a class module reach the project scope. A class module's
other members need an instance to be reached through, but a declared type needs none
([**RD-VBAL §5.2.3** Module Declarations](rd-vbal.5.2.3.module-declarations.md), §5.2.3.3 and §5.2.3.4).

A form's class has the members of the form besides those its code declares. A module-level declaration of one of those names is
[VBC09372](../diagnostics/vbc09372.md), whatever it declares: a `Sub`, a `Function`, a `Property`, a `Declare`, a variable or a constant, `Public` or
`Private`.

|Form|The names|
|---|---|
|A Visual Basic 6.0 form or MDI form|Those of the members of `VB.Form` or `VB.MDIForm`, `Name` and `Count` included.|
|A UserForm|Those of the members of `MSForms.UserForm` and of the methods of the form object (`Show`, `Hide`, `Move`, `PrintForm`, `WhatsThisMode`). The properties of the form object (`Tag`, `Name`, `Left`, `Width`, `Visible`, `StartUpPosition`, `HelpContextID`…), which the designer gives every form, are free.|

Locals, parameters, the constants of an `Enum` and declarations in a `#If` branch that is not compiled are free, as are the names of the members that RD-VBA
adds to the form and of the form's events. `Scroll` and `Zoom`, events of a UserForm that are also its members, are refused.


## 5.2.4.1 Non-Syntactic Class Characteristics

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.4.1** Non-Syntactic Class Characteristics](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/73a89f41-1c32-460e-a2b5-73a0c1971636).

[VBClassModuleSymbol](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBClassModuleSymbol.html).`AutomationKind`
([VBAutomationKind](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBAutomationKind.html)) distinguishes an Automation-capable
class module from an `IUnknown`-only class module:

|`AutomationKind`|Class module|
|---|---|
|`Dispatch`|Automation-capable (`VT_DISPATCH`). This is the default.|
|`Unknown`|`IUnknown`-only.|

Every RD-VBA class module has `AutomationKind` `Dispatch` (`VT_DISPATCH`). See
[**RD-VBAL §6.1.1** Predefined Enums](rd-vbal.6.1.1.predefined-enums.md) (§6.1.1.16 `VbVarType`).

### 5.2.4.1.1 Class Accessibility and Instancing

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.4.1.1** Class Accessibility and Instancing](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/a09fd48e-abed-4da8-8c4c-a110bf4ef6b6).

The accessibility and instancing of a class module are determined by two module attributes
([**RD-VBAL §3.1.1** Attributes](rd-vbal.3.1.1.attributes.md), §3.1.1.2 and §3.1.1.3):

|Attribute|Determines|Value|
|---|---|---|
|`VB_Exposed`|Whether a class module is visible at all to a _referencing project_.|`False` for _private modules_, `True` for _public modules_.|
|`VB_Creatable`|Whether a class module can be directly instantiated using a `New` (or `CreateObject`) expression from a _referencing project_.|Must be `False` in a **VBA** module. May be `True` in a **VB6** module, for RD-VBA clients that support the **VB6** language.|

A _public module_ may be consumed by a referencing project. Whether a new instance of a public module can be created
outside the _enclosing project_ that defines it depends on the value of its `VB_Creatable` attribute.

A _not-creatable_ class module can only be directly instantiated within the project it is defined in (the
_enclosing project_). An instance of a not-creatable class may be consumed by any referencing project if the class
module is _exposed_.

Together, `VB_Creatable` and `VB_Exposed` determine the _instancing mode_ of a class module:

|Instancing mode|`VB_Exposed`|`VB_Creatable`|
|---|---|---|
|`Private`|`False`|`False`|
|`PublicNotCreatable`|`True`|`False`|
|`PublicCreatable`|`True`|`True`|

The `PublicCreatable` instancing mode is not a legal **VBA** configuration. **RD-VBA** implementations may allow it,
with _semantic flags_ issued, if the _host environment_ is configured to allow building _library projects_.

### 5.2.4.1.2 Default Instance Variables Static Semantics

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.4.1.2** Default Instance Variables Static Semantics](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/189fb41b-cc3a-4999-a6d2-ba89f72d2870).

The `VB_PredeclaredId` attribute ([**RD-VBAL §3.1.1** Attributes](rd-vbal.3.1.1.attributes.md), §3.1.1.6)
determines whether the _environment host_ declares a global _auto-object_ instance of the class with a _predeclared
ID_. The _identifier name_ of that global auto-object is the same as the name of the class module it is a
predeclared instance of.

A default instance is what object-oriented VBA code is built on: a _factory method_ called off a stateless default instance
(`Set w = Widget.Create(42)`) returns a new object, often through an interface that only exposes getters, while the
setters it uses to initialize the object are `Friend` members that only the factory calls.

#### Static Semantics

- A class module with `VB_PredeclaredId = True` has a
  [VBPredeclaredInstanceSymbol](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.VBPredeclaredInstanceSymbol.html): a global
  variable named after the class, whose declared type is that class.
- The predeclared instance variable is created as if declared `As New`. It is an _automatic instantiation variable_
  (`SymbolProperties.AutoInstantiated`,
  [**MS-VBAL §2.5.1** Automatic Object Instantiation](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/fef06761-45b9-48c2-825c-b75c28aee9b5);
  [**RD-VBAL §2.5.1** Runtime Entities](rd-vbal.2.5.1.runtime-entities.md)), like any variable declared with an
  `As New` clause ([**RD-VBAL §5.2.3** Module Declarations](rd-vbal.5.2.3.module-declarations.md), §5.2.3.1.1).
- In the _default binding context_ (`ISymbolResolver.ResolveValue`), a class name binds to the class module's
  predeclared instance variable. A class is a value in that context only through its predeclared instance
  ([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)).
- A class that is not predeclared has no default instance.

Deferred class types cannot be presumed to have a default instance
([**RD-VBAL §2.4.4** Deferred Types](rd-vbal.2.4.4.deferred-types.md)).

> [!IMPORTANT]
> **MS-VBAL §5.2.4.1.2** says: "It is invalid for this named variable to be the target of a Set assignment". **MS-VBA**
> compiles a `Set` to a default instance and runs it, and so does **RD-VBA**: the default instance variable is a valid
> `Set` target, whatever is assigned to it (see [**RD-VBAL §5.4.3.9** Set Statement](rd-vbal.5.4.3.9.set-statement.md)).
> Two default instances are not, in MS-VBA as in RD-VBA:
>
> - The default instance of an extensible class, a document module such as `ThisWorkbook` or `Sheet1`
>   ([**RD-VBAL §3.1.1.8** `VB_Extensible`](rd-vbal.3.1.1.attributes.md)). The host gives each of its documents a
>   property of that name, and a `Set` of it, whatever is assigned, is compile error
>   [`VBC09345`](../diagnostics/vbc09345.md) _Invalid use of property_.
> - The host's `Debug` object. `Set Debug = …` is compile error [`VBC00001`](../diagnostics/vbc00001.md) _Syntax error_,
>   as is any use of `Debug` other than its own statements
>   ([**RD-VBAL §5.4.2.23** Assert Statement](rd-vbal.5.4.2.23.assert-statement.md)).

The language server reads the attribute off the module, with the module's other directives
([ModuleDirectives](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.ModuleDirectives.html)`.PredeclaredId`, beside `.Creatable` and
`.Extensible`), and the environment host is told it when the module's symbols are defined. The host defines the
default instance then, before the code of any module is loaded, so that the code of every module can name it.

#### Runtime Semantics

|What the code does|What happens|
|---|---|
|Refers to the class's name for the first time|The reference creates the object, and runs its `Class_Initialize`.|
|Refers to it again|The same object. `Class_Initialize` runs once.|
|`Widget Is Nothing`|`False`: the default instance is never `Nothing` when it is referred to.|
|`Widget.Size = 3`, then `Widget.Size`|`3`: the default instance is a variable, and what is assigned to its members stays with it.|
|`Widget.Create(42)`, a member of the class|A call on the default instance, like a call on any other object of the class.|
|`Me Is Widget`, in the code of the class|`True` in a member called on the default instance, `False` in one called on any other object: the usual guard against a member being called on the wrong one.|
|`Set Widget = Nothing`|The default instance lets go of its object, whose `Class_Terminate` runs if nothing else holds it: its state is gone. The next reference to `Widget` creates another object, and runs `Class_Initialize` again, before anything sees the variable - `Widget Is Nothing` is still `False`.|
|`Set Widget = New Widget`|The default instance holds the new object from then on.|

The module of a predeclared class can be defined again, as a shell does for every line it reads; the default instance
keeps the object it holds.

#### Semantic Flags

The semantic model of a class module (`ModuleSemanticModel.Class`) carries
[ClassModuleSemanticFlags](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Flags.ClassModuleSemanticFlags.html), the facts an analyzer
needs to tell a stateless default instance - the factory - from one that holds state
([**RD-VBAL §1.1.3** Core Semantic Flags](rd-vbal.1.1.3.core-semantic-flags.md)). A standard module has none.

|Flag|The class module|
|---|---|
|`DefaultInstance`|Is predeclared (`VB_PredeclaredId = True`).|
|`Stateful`|Declares a module-level variable, or a member with a `Static` local: each object of the class holds state of its own.|

A predeclared class with `DefaultInstance` and not `Stateful` has a stateless default instance: a call on it can't
leave anything behind for the next one.

> [!NOTE]
> **Not implemented.** The analysis does not report an `Is Nothing` check on a default instance as _statically constant_ (`False`,
> [**RD-VBAL §5.6.9.7** Is Operator](rd-vbal.5.6.9.7.is-operator.md)).


## 5.2.4.2 Implements Directive

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.2.4.2** Implements Directive](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/da526020-9b41-44a6-a5f3-47a7ac255a9e).

The `Implements` directive specifies that the (class) module _implements_ an _interface class_
([**RD-VBAL §3.1** Attributes and Directives](rd-vbal.3.1.attributes-directives.md)).

If a class module specifies any `Implements` directives, the interfaces specified by those directives are included
in the class type's `SuperTypes` array
([VBClassType](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Types.Complex.VBClassType.html);
[**RD-VBAL §2.4.2** Non-intrinsic Types](rd-vbal.2.4.2.non-intrinsic-types.md)).

A class module also implements `Class` implicitly, which is among its implemented interfaces without a directive
([**RD-VBAL §5.3.1.10**](rd-vbal.5.3.1.10.lifecycle-handler-declarations.md)). The directives below are the ones the source writes
in live code: its `ImplementedInterfaceNames`.

A directive in a branch of an `#If` block that is not live is not part of the module (**MS-VBAL §3.4**): the class does not implement its interface and needs
no member for it. The class module symbol keeps those names apart (`ExcludedImplementedInterfaceNames`), for what reads the code as written:

- Navigation and rename follow the directive as any other.
- A procedure named for a member of that interface is still an implementation to the analyzers.
- The class it names still has `ClassModuleSemanticFlags.Implemented`.

### Static Semantics

`ImplementsSemantics` checks the directives of a class module and what they
require of it.

- The class a directive names must exist (`VBC09311` otherwise, as for any type that does not), cannot be the class of the
  module itself, and cannot be named by more than one directive of the module. A class whose public variables or methods
  have an underscore in their names cannot be an interface class, and the implemented interface name prefix of an
  interface, its name and an underscore, cannot begin that of another: [VBC09328](../diagnostics/vbc09328.md).
- The module must declare an implemented name declaration, `InterfaceName_MemberName`, for each public method of the interface class,
  of the same kind, and for each public variable the property accessors its declared type calls for: a `Property Get` and a `Property Let`, a
  `Property Set` in place of the `Let` when the variable is an `Object` or a class, and all three when it is a `Variant`:
  [VBC09329](../diagnostics/vbc09329.md). The `Private` members of the interface class are not part of its interface.

What an implemented name declaration must be is [**RD-VBAL §5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md).

What is wrong with a directive is reported where the directive is written: the class module symbol carries the range of each directive
(`VBClassModuleSymbol.ImplementedInterfaceLocations`, one for each of the `ImplementedInterfaceNames`), and an interface the module does not
implement completely is reported at the directive that names it. A symbol that was not read from source has no ranges, and is reported at the module.

A directive in an extensible module (`VB_Extensible = True`, [**RD-VBAL §3.1.1.8**](rd-vbal.3.1.1.attributes.md)) is invalid:
[VBC09328](../diagnostics/vbc09328.md). A document module ([**RD-VBAL §2.2.3.3**](rd-vbal.2.2.3.projectfile.md)) is an extension module too, where
**MS-VBAL §5.2.4.2** says the directive "cannot occur", and MS-VBA compiles and runs it (recorded in Excel): RD-VBA checks it as any class module's, and
warns that the specification says otherwise ([RDC11024](../diagnostics/rdc11024.md)).

The environment host learns of the directives from the language server: `DefineSymbolsParams.ImplementedInterfaceNames` carries the
interface names a module's directives name, and the host composes the module's class symbol from them and from the members it has been
sent (`ISessionSymbols.TryComposeClassModule`), resolving the interfaces again over every class module it knows whenever one is
composed, so the order the modules are defined in does not matter.

> [!WARNING]
> Extensible ("document") modules cannot specify any `Implements` directives.
>
> MS-VBA does not strictly enforce this rule. In MS-VBA, an `Implements` directive in an extensible module can cause
> host application instabilities, source project corruption, and host application crashes.
>
> **RD-VBA** must explicitly and statically deny `Implements` directives in extensible modules, as a normal
> compile-time error.


## 5.2.4.3 Event Declaration

This section corresponds to [**MS-VBAL §5.2.4.3** Event Declaration](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/ff9d44a9-7a89-474e-9546-a1b169d38a26).

An `Event` declaration defines an event member of the class module. It is a `VBEventMemberSymbol`: its name, and its parameters, which describe the arguments a `RaiseEvent` ([**RD-VBAL §5.4.2.20**](rd-vbal.5.4.2.20.raiseevent-statement.md)) must give and the parameter list a handler must have ([**RD-VBAL §5.3.1.8**](rd-vbal.5.3.1.8.event-handler-declarations.md)); it defines no variable. An `Event` without an access modifier is `Public`. `VBClassModuleSymbol.Events` lists them, and `FindEvent` finds one by name, without regard to case.

The event symbols and their parameters are among the member descriptors the environment host receives, so a class's events are known where `RaiseEvent` runs.

An event name must be unique within the class module, reported as a duplicate declaration (`VBC09303`) when it is not, and
must not contain an underscore, which is what separates a handler's variable from its event:
[VBC09325](../diagnostics/vbc09325.md). Both are reported by
`ClassModuleEventSemantics`.
