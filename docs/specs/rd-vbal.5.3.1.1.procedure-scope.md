# 5.3.1.1 Procedure Scope

This section corresponds to [**MS-VBAL §5.3.1.1** Procedure Scope](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/d1bd9698-ff9d-4945-9518-ad6009e5544d).

## Static Semantics

|Access level|Declared in|Accessible from|
|---|---|---|
|`Public`, or no modifier|Any module|Every module of the project, and the projects that reference it where the module is accessible to them ([**RD-VBAL §2.2.3.2**](rd-vbal.2.2.3.projectfile.md#references-to-projects)).|
|`Private`|Any module|Its own module.|
|`Friend`|A class module only|Every module of the class's own project. Code of a referencing project does not see the member: completion does not offer it, and an early-bound access of it is refused as an access of a `Private` member is.|

A `Friend` procedure of a standard module is [VBC09384](../diagnostics/vbc09384.md) _Only valid in object module_.

A property whose `Property Get` is `Public` and whose `Property Let` or `Property Set` is `Friend` or `Private` can be read by a referencing
project. A `Set` of it is refused as the [**RD-VBAL §5.4.3.9** Set Statement](rd-vbal.5.4.3.9.set-statement.md) refuses a `Set` of a read-only property.
A `Let` of it is refused as below.

An early-bound `Let` of a property that has a `Property Get` and a `Property Let` the code cannot reach is a compile error, as in MS-VBA (recorded in
Excel), whatever the `Property Get` returns. Through an object, this is so of a target written with arguments too, unless the property takes none and
returns a `Variant` or an object, whose result the arguments may index.

|`Property Let` the code cannot reach|Error|
|---|---|
|A `Private` one, through an object, from any code. This includes `Me` and another object of the class, inside the class.|[`VBC09316`](../diagnostics/vbc09316.md) _Method or data member not found_|
|A `Friend` one of another project's class, through an object.|`VBC09316`|
|A `Private` one of a standard module, named through the module from another module.|`VBC09316`|
|A `Private` one of a standard module, by its bare name from another module that states `Option Explicit`.|[`VBC09302`](../diagnostics/vbc09302.md) _Variable not defined_|

The bare name inside the class or the module calls the `Property Let`. A property that has no `Property Let` is read-only
([`VBC09341`](../diagnostics/vbc09341.md)).

## Runtime Semantics

A late-bound access (the object is an `Object` or a `Variant`), and `CallByName`, reach a member by its name
([**RD-VBAL §5.6.3** Member Resolution](rd-vbal.5.6.3.member-resolution.md)). Where the code sees a `Public` accessor of a property, every accessor of
it runs, a `Private` or a `Friend` one included. MS-VBA runs them too (recorded in Excel for a `Let`, a `Set` and a read from the class's own project,
and for a `Let` from a referencing project).

**RD-VBA differs from MS-VBAL** here: it runs a `Private` accessor from outside its class, and a `Friend` one from a referencing project, which
**MS-VBAL §5.3.1.1** does not make accessible.

**RD-VBA differs from MS-VBA:** a `Friend` member with no `Public` accessor of its name, a property whose accessors are all `Friend` included, runs
late-bound in its own project, where MS-VBA raises error 438 (recorded in Excel).

|Code of|`Friend` member, no `Public` accessor of its name|`Friend` or `Private` accessor of a property that has a `Public` one|
|---|---|---|
|The class's own project|Runs.|Runs.|
|A referencing project|Run-time error 438, as for a name the class does not declare.|Runs.|

Any other `Private` member is error 438.

Where the class of the object is known, a hint reports each of the two differences:
[RDC11048](../diagnostics/rdc11048.md), a `Friend` member called from its own project, which MS-VBA makes error 438; and
[RDC11057](../diagnostics/rdc11057.md), an accessor run that **MS-VBAL §5.3.1.1** does not make accessible. Neither is reported for a parameter, an element of
a collection, what a function declared `Object` or `Variant` returns, or `CallByName`.

> [!NOTE]
> **Not implemented.** In a `With .Member` block inside another `With` block, the object of the inner block is not treated as late-bound: an accessor
> the code does not see does not run there.

## Implementation

|Type or member|Role|
|---|---|
|`ProjectVisibility`|Which members of a class the code of a project sees, for completion, early binding and late binding, and which accessors a late-bound access reaches.|
|`ReferencedProjectSymbols`|The names a project is compiled against for each project it references, without its `Friend` members. The session that runs the code has every member.|
|`PublicMemberSemantics`|Raises VBC09384.|
