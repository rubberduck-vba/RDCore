# 2.6.2 Semantic Compilation Errors

A **semantic compilation error** is raised by the static semantics layer while walking the *abstract syntax tree* (AST) with symbol information. Examples are a duplicate declaration, an undefined name, and a type mismatch in a constant expression.

|||
|---|---|
|Code family|`VBC`, range `VBC09300`–`VBC09999`|
|Title|_Compile error_|
|Raised by|the static semantics layer (abstract syntax tree)|
|Source metadata|[VBCompileErrorInfo](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Errors.VBCompileErrorInfo.html)|
|Severity|`Error`|
|Detail|the offending symbol / expression, on `Diagnostic.data`|

## Numeric Range

`VBCompileErrorId` reserves the range `[9300..]` for semantic compilation errors: errors issued from the static semantics analysis pass report a value greater than or equal to 9300. MS-VBAL does not distinguish a compile-time error raised in CST semantics from one raised in AST semantics; RDCore splits [syntax errors](rd-vbal.2.6.1.syntax-errors.md) and semantic compilation errors by their source metadata type: `VBSyntaxErrorInfo` for the parser, `VBCompileErrorInfo` for the static semantics.

Compilation errors issued from a *language core extension* report a `VBCompileErrorId` value between 8000 and 9299; see [**RD-VBAL §1.1.4** Core Diagnostics](rd-vbal.1.1.4.core-diagnostics.md). RD-VBA's own compile errors are in that range too: `VBC08001`, the execution policy's.

## Emission

Semantic compilation errors are emitted by the resolver and the static semantic pass.

[ICoreDiagnosticsFactory](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Diagnostics.ICoreDiagnosticsFactory.html)`.FromVBCompileError` is the projection for semantic compilation errors, the counterpart of `FromVBSyntaxError`. The RDCore.Diagnostics handler for `rdcore/diagnostics/document` projects through it the compile errors of the static pass (the module's declaration errors and each procedure's compile errors), beside the syntax errors of the parse result, so they reach the `textDocument/diagnostic` pull; see [**RD-VBAL §2.6.5** Diagnostics Pipeline](rd-vbal.2.6.5.diagnostics-pipeline.md). A _Variable not defined_ error at the name of a host's document is left out: [`RDC01005`](../diagnostics/rdc01005.md) says why that name names nothing.

## Published Codes

|Code|Title|Condition|
|---|---|---|
|[`VBC08001`](../diagnostics/vbc08001.md)|Blocked by the execution policy|a call or an `Open` or `Name` statement of a category the environment's execution policy halts, known from the bound code: a `Declare` called, a standard-library member that states its category, an `Open` by its mode, a `Name` ([**RD-VBAL §2.6.3**](rd-vbal.2.6.3.runtime-errors.md#run-time-errors-raised-by-the-execution-policy)); raised by the module loader at each one; the module does not load|
|[`VBC09306`](../diagnostics/vbc09306.md)|Invalid ReDim|a `ReDim` re-dimensions a member of an object declared `As Object` (of a declared class, it is `VBC09316`)|
|[`VBC09307`](../diagnostics/vbc09307.md)|Expected array|`LBound` or `UBound` of what never holds an array: a variable declared as a number, a `String`, a `Boolean`, a `Date`, an object, a class or a user-defined type; a project, a module or an enumeration|
|[`VBC09309`](../diagnostics/vbc09309.md)|Label not defined|a jump names a line label or line number the procedure does not define|
|[`VBC09310`](../diagnostics/vbc09310.md)|Type mismatch|a value is of a type that cannot be let-coerced to the type it is used as|
|[`VBC09312`](../diagnostics/vbc09312.md)|Exit Do not within Do...Loop|an `Exit Do` statement is not lexically inside a `Do` loop|
|[`VBC09313`](../diagnostics/vbc09313.md)|Exit For not within For...Next|an `Exit For` statement is not lexically inside a `For` or `For Each` loop|
|[`VBC09314`](../diagnostics/vbc09314.md)|Exit Function not allowed in Sub or Property|an `Exit Function` statement is in a `Sub`, or in a `Property Let` or `Property Set` (it is accepted in a `Property Get`, as MS-VBA does)|
|[`VBC09315`](../diagnostics/vbc09315.md)|Exit Property not allowed in Function or Sub|an `Exit Property` statement is in a `Sub` or a `Function`|
|[`VBC09316`](../diagnostics/vbc09316.md)|Method or data member not found|a member is accessed on a type known not to have it, or a `Let` through an object, in the class's own project, names a property whose `Property Let` is `Private` and whose `Property Get` returns neither a `Variant` nor an object ([**RD-VBAL §5.3.1.1**](rd-vbal.5.3.1.1.procedure-scope.md))|
|[`VBC09317`](../diagnostics/vbc09317.md)|Invalid use of Me|Me is written where there is no object it could be|
|[`VBC09318`](../diagnostics/vbc09318.md)|With expression outside With block|a leading-dot member has no enclosing With block|
|[`VBC09319`](../diagnostics/vbc09319.md)|Duplicate label definition|a procedure defines the same line label or line number more than once|
|[`VBC09320`](../diagnostics/vbc09320.md)|Inconsistent property accessors|a property's Get/Let/Set sharing a name do not together describe one valid property|
|[`VBC09321`](../diagnostics/vbc09321.md)|Argument required for Property Let or Property Set|a Property Let or Property Set declares no parameters at all|
|[`VBC09322`](../diagnostics/vbc09322.md)|Event not defined|a RaiseEvent names an event the class module it is written in does not declare|
|[`VBC09323`](../diagnostics/vbc09323.md)|Wrong number of arguments or invalid argument for event|a RaiseEvent's arguments are not compatible with the parameter list of its event|
|[`VBC09324`](../diagnostics/vbc09324.md)|Invalid type for WithEvents variable|a WithEvents variable is not declared as a specific class that has an event, or is declared as the class of its own module|
|[`VBC09325`](../diagnostics/vbc09325.md)|Invalid event name|the name of an Event declaration contains an underscore|
|[`VBC09326`](../diagnostics/vbc09326.md)|Invalid event handler|a procedure named for a WithEvents variable and an event of its class is not a subroutine, or has a parameter list incompatible with the event's|
|[`VBC09327`](../diagnostics/vbc09327.md)|ByVal argument not allowed here|no longer raised: an argument written `ByVal` where MS-VBA refuses it is the error MS-VBA reports ([**RD-VBAL §5.6.13.1**](rd-vbal.5.6.13.index-expressions.md#56131-argument-lists))|
|[`VBC09328`](../diagnostics/vbc09328.md)|Invalid Implements directive|an Implements directive names the class itself, a class another directive names, a class with an underscore in a public member, or an interface whose prefix begins another's|
|[`VBC09329`](../diagnostics/vbc09329.md)|Object module needs to implement all members of its interface|a public variable or method of an interface class has no implemented name declaration|
|[`VBC09330`](../diagnostics/vbc09330.md)|Invalid implemented member|an implemented name declaration is not the kind of declaration its member is, or its parameters or type are not equivalent|
|[`VBC09331`](../diagnostics/vbc09331.md)|Sub or Function not defined|a statement the language the code is written in does not have: a bare `Print` outside the platform's BASIC|
|[`VBC09332`](../diagnostics/vbc09332.md)|Exit Sub not allowed in Function or Property|an `Exit Sub` statement is in a `Function` or a property|
|[`VBC09333`](../diagnostics/vbc09333.md)|Variable required|an expression that is certainly not a variable (a literal, an operator's result, a constant, a function of the library) is the target of an assignment (`Let`, `Set`, `LSet`, `RSet`; but a `Let` may assign to a function of the library whose declared type is a class, `Object` or `Variant`), of a `Mid` statement or of a `ReDim` statement, the control variable of a `For` or `For Each` loop, or the variable a `Line Input #`, `Input #` or `Get` reads into; or a constant is an element of an `Erase` statement; or a `WithEvents` variable named alone controls a `For Each`. A member of a class or of an object bound late, written after a dot without arguments, is not a variable for `Mid`, `Input #` or `Get`. Nor is an item of a variable declared `Object` or as a class (`d("k")`) for `Input #`|
|[`VBC09334`](../diagnostics/vbc09334.md)|Access not valid for the file mode|the `Access` clause of an `Open` statement is not one its `For` mode allows|
|[`VBC09335`](../diagnostics/vbc09335.md)|Type-declaration character does not match declared data type|a name is written with the type-declaration character of a type other than the one it was declared as|
|[`VBC09336`](../diagnostics/vbc09336.md)|Private Enum and user defined types cannot be used as parameters or return types for public procedures, public data members, or fields of public user defined types|a public member is declared with a private `Enum` - a variable, a result, a parameter - or, in a class module, with a private user-defined type; as MS-VBA has it, not a field of a `Public Type`, and not a private type in a standard module|
|[`VBC09337`](../diagnostics/vbc09337.md)|Constants, fixed-length strings, arrays, user-defined types and Declare statements not allowed as Public members of object modules|a class module declares one of them as a public member, or a `Global` variable|
|[`VBC09338`](../diagnostics/vbc09338.md)|Cannot define a Public user-defined type within an object module|a class module declares a `Public Type`, or a `Type` with no modifier|
|[`VBC09339`](../diagnostics/vbc09339.md)|Argument not optional|a function or a `Property Get` with a parameter that is neither `Optional` nor a `ParamArray` is named without an argument list where its value is taken, outside its own body (MS-VBAL §5.6.2.1); or an object whose default member takes an argument (a `Collection`) is where a value is expected: assigned to a variable of a value type, an operand, an argument of a parameter of a value type or of a library function that reads a value; see [**RD-VBAL §5.5.1.1**](rd-vbal.5.5.1.1.static-semantics.md)|
|[`VBC09340`](../diagnostics/vbc09340.md)|Expected Function or variable|a `Sub` where a value is expected|
|[`VBC09341`](../diagnostics/vbc09341.md)|Can't assign to read-only property|a `Let` of a property that has a `Property Get` and no `Property Let` (with a `Private` one, through an object in the class's own project, it is `VBC09316`)|
|[`VBC09342`](../diagnostics/vbc09342.md)|Wrong number of arguments or invalid property assignment|an argument no parameter takes|
|[`VBC09343`](../diagnostics/vbc09343.md)|LSet allowed only on strings and user-defined types|the target of an `LSet` statement|
|[`VBC09344`](../diagnostics/vbc09344.md)|RSet allowed only on strings|the target of an `RSet` statement|
|[`VBC09345`](../diagnostics/vbc09345.md)|Invalid use of property|a `Set` of a property that has a `Property Get` and no `Property Set`; early-bound, a `Let` of a property of an object that has only a `Property Set`, or a `Set` of one that has only a `Property Let`; a `Set` of the default instance of an extensible class (a document module); a property named by a call statement; the name of a property with no `Property Get`, read in its own `Property Let` or `Property Set`|
|[`VBC09346`](../diagnostics/vbc09346.md)|Assignment to constant not permitted|a `Let` or a `Set` of a constant|
|[`VBC09347`](../diagnostics/vbc09347.md)|Object required|a `Set` of a variable that holds no object|
|[`VBC09348`](../diagnostics/vbc09348.md)|Named argument already specified|a parameter given two arguments|
|[`VBC09349`](../diagnostics/vbc09349.md)|Named argument not found|a named argument the procedure does not declare|
|[`VBC09350`](../diagnostics/vbc09350.md)|Constant expression required|a constant's value reads a variable or calls a function, or names the constant itself|
|[`VBC09351`](../diagnostics/vbc09351.md)|Invalid data type for constant|a constant's value is `Nothing`|
|[`VBC09352`](../diagnostics/vbc09352.md)|Overflow|a constant's value does not fit its type|
|[`VBC09353`](../diagnostics/vbc09353.md)|Division by zero|a constant's value divides by zero|
|[`VBC09354`](../diagnostics/vbc09354.md)|Invalid qualifier|a member is accessed on a value that has no members|
|[`VBC09355`](../diagnostics/vbc09355.md)|Function call on left-hand side of assignment must return Variant or Object|a call of a function is assigned|
|[`VBC09356`](../diagnostics/vbc09356.md)|Wrong number of dimensions|an element of an array is selected by the wrong number of subscripts|
|[`VBC09357`](../diagnostics/vbc09357.md)|Array already dimensioned|an array declared with fixed dimensions is given others|
|[`VBC09358`](../diagnostics/vbc09358.md)|For control variable already in use|a loop is controlled by the variable of a loop it is nested in|
|[`VBC09359`](../diagnostics/vbc09359.md)|Invalid Next control variable reference|a `Next` statement names a variable that is not the control variable of its loop|
|[`VBC09360`](../diagnostics/vbc09360.md)|Can't assign to array|an array declared with fixed dimensions is assigned an array, or given to an array `Property Let`|
|[`VBC09361`](../diagnostics/vbc09361.md)|ByRef argument type mismatch|a variable is passed to a `ByRef` parameter of another type|
|[`VBC09362`](../diagnostics/vbc09362.md)|Type mismatch: array or user-defined type expected|a parameter declared as an array is given what is no array of its element type: an array of another element type, a `Variant`, a scalar, an array in parentheses|
|[`VBC09363`](../diagnostics/vbc09363.md)|Expected variable or procedure, not module|the name of a standard module is used by itself, as a value or a procedure|
|[`VBC09364`](../diagnostics/vbc09364.md)|Expected Sub, Function, or Property|a call statement names a variable or a constant of the procedure, not a procedure|
|[`VBC09365`](../diagnostics/vbc09365.md)|Range has no values|an array is declared with an upper bound less than its lower bound|
|[`VBC09366`](../diagnostics/vbc09366.md)|A module is not a valid type|a declaration is typed with the name of a standard module|
|[`VBC09367`](../diagnostics/vbc09367.md)|Invalid use of AddressOf operator|an `AddressOf` expression names a method of a class module, or of an object|
|[`VBC09368`](../diagnostics/vbc09368.md)|Invalid use of New keyword|a variable is declared `As New` of a type that is not a class, of a library's class that cannot be created, of another project's class that is not creatable, or `WithEvents`|
|[`VBC09369`](../diagnostics/vbc09369.md)|Can't change data types of array elements|a `ReDim` gives an array elements of another type than it is declared with, `As New` included|
|[`VBC09370`](../diagnostics/vbc09370.md)|Expected procedure, not variable|a call statement names a variable or a constant of a module, not a procedure|
|[`VBC09371`](../diagnostics/vbc09371.md)|Array argument must be ByRef|an argument of an array parameter is written `ByVal`|
|[`VBC09372`](../diagnostics/vbc09372.md)|Member already exists in an object module from which this object module derives|the code of a form declares something with the name of one of its controls, or of one of the form's own members|
|[`VBC09373`](../diagnostics/vbc09373.md)|Automation type not supported in Visual Basic|a type is written with the name of a library's module, `Strings`|
|[`VBC09374`](../diagnostics/vbc09374.md)|Expected user-defined type, not project|a type is written with the name of a project or a library, `VBA`|
|[`VBC09375`](../diagnostics/vbc09375.md)|Invalid length for fixed-length string|a `String * n` is declared with a length under 1 or past 65526|
|[`VBC09376`](../diagnostics/vbc09376.md)|Expected variable or procedure, not project|a project, `VBA`, is written where a value is|
|[`VBC09377`](../diagnostics/vbc09377.md)|Expected variable or procedure, not enum type|an enumeration, `Color`, is written where a value is|
|[`VBC09378`](../diagnostics/vbc09378.md)|With object must be user-defined type, Object, or Variant|a `With` block is about a value that has no members|
|[`VBC09379`](../diagnostics/vbc09379.md)|For Each may only iterate over a collection object or an array|a `For Each` loop iterates a value that has no elements|
|[`VBC09380`](../diagnostics/vbc09380.md)|Out of memory|a module declares more than 10,000 names at module level (RD-VBA's cap, below the 10,800-11,000 at which MS-VBA refuses a module, recorded in Excel), or a fixed-size array of more elements than RD-VBA holds of its type ([**RD-VBAL §5.4.3.3**](rd-vbal.5.4.3.3.redim-statement.md)); the message is MS-VBA's|
|[`VBC09383`](../diagnostics/vbc09383.md)|There is no host application to evaluate the expression|a name in brackets (`[A1]`) names nothing that is declared, with or without `Option Explicit`: an expression for a host application, which RD-VBA does not have|
|[`VBC09384`](../diagnostics/vbc09384.md)|Only valid in object module|a procedure of a standard module is declared `Friend` ([**RD-VBAL §5.3.1.1**](rd-vbal.5.3.1.1.procedure-scope.md)), or a standard module has a `WithEvents` variable, an `Implements` directive or an `Event` ([**RD-VBAL §5.2.3**](rd-vbal.5.2.3.module-declarations.md), [**§5.2.4**](rd-vbal.5.2.4.class-module-declarations.md))|
|[`VBC09385`](../diagnostics/vbc09385.md)|Not a legal object name|a module's name (its `VB_Name`, or its file's when it has none) is a reserved identifier (**MS-VBAL §4.2**, §3.3.5.2), which Office VBA's editor refuses as the name of a module and VB6 builds; RD-VBA does not raise it: the module loads, with the warning [RDC11054](../diagnostics/rdc11054.md)|
|[`VBC09386`](../diagnostics/vbc09386.md)|Name conflicts with existing module, project, or object library|a module's name (its `VB_Name`, or its file's when it has none) is the name of a library or a project that its project references, the standard library `VBA` among them (**MS-VBAL §4.2**, **§4.1**); the module does not load. A module named as its own project keeps the name: RD-VBA differs from MS-VBA, which refuses it as §4.2 does. A module of a referenced project, loaded into the session of the project that references it, is checked against `VBA` alone: the session does not have that project's own references. Two modules of a project with one name, case aside, are each this error (**MS-VBAL §4.2**), which the language server reports itself: neither is defined in the host, and a run of the program is refused. Two plain parts of one name, and two parts of one module in one file ([**RD-VBAL §5.1**](rd-vbal.5.1.module-body-structure.md#modules-of-parts)), are this error too, raised by `ModuleAssembly`|
|[`VBC09387`](../diagnostics/vbc09387.md)|Duplicate Option statement|a module states an option directive (`Option Compare`, `Option Base`, `Option Explicit`, `Option Private Module`) more than once, whatever its value (**MS-VBAL §5.2.1**); reported at each statement after the first, and the module does not load. A directive stated in each branch of an `#If` block is stated once|
|[`VBC09388`](../diagnostics/vbc09388.md)|Module part of another kind|a part of a module is not of the module's kind, its plain part's or its first part's ([**RD-VBAL §5.1**](rd-vbal.5.1.module-body-structure.md#modules-of-parts)); raised by `ModuleAssembly`, at the word of the part's kind; the module does not load|
|[`VBC09389`](../diagnostics/vbc09389.md)|Module directive stated differently|two parts of a module state one of its directives differently: its visibility, `Creatable`, its default instance or its description ([**RD-VBAL §5.1**](rd-vbal.5.1.module-body-structure.md#modules-of-parts)); raised by `ModuleAssembly`, at each later statement that differs; the module does not load|
|[`VBC09391`](../diagnostics/vbc09391.md)|ParamArray must be declared as an array of Variant|a `ParamArray` of a `Sub`, a `Function` or a `Property Get` is written with neither `()` nor a type ([**RD-VBAL §5.3.1.5**](rd-vbal.5.3.1.5.parameter-lists.md))|
|[`VBC09392`](../diagnostics/vbc09392.md)|For Each control variable must be Variant or Object|the control variable of a `For Each` loop over an object or a `Variant` is a number, a `String`, a `Boolean` or a `Date` ([**RD-VBAL §5.4.2.4**](rd-vbal.5.4.2.4.for-each-statement.md))|
|[`VBC09393`](../diagnostics/vbc09393.md)|Invalid use of Null|the condition of a `#If` or a `#ElseIf` is `Null` (**MS-VBAL §3.4.2**); raised by `PrecompilerLiveBranchEvaluator`, at the condition; the module does not load. A condition that is a `String` or `Empty` is `VBC09310`, and an object `VBC09304`|

Instruction-list lowering reports `VBC09309` for a `Jump`/`JumpTable` label operand that does not resolve, and `VBC09319` for a repeated label definition; see [**RD-VBAL §3.5.3** Lowering Block Statements](rd-vbal.3.5.3.lowering-block-statements.md). `VBC09320` and `VBC09321` are raised by `ScopeTreeSymbolResolver`; see [**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md). `VBC09322` and `VBC09323` are raised by `StatementStaticSemanticsEvaluator`; see [**RD-VBAL §5.4.2.20** RaiseEvent Statement](rd-vbal.5.4.2.20.raiseevent-statement.md). `VBC09324`, `VBC09325` and `VBC09326`, and a repeated event name as `VBC09303`, are raised by `ClassModuleEventSemantics`, which checks what a class module declares about events; see [**RD-VBAL §5.2.4.3**](rd-vbal.5.2.4.class-module-declarations.md), [**§5.2.3.1.2**](rd-vbal.5.2.3.module-declarations.md) and [**§5.3.1.8**](rd-vbal.5.3.1.8.event-handler-declarations.md). An argument written `ByVal` where MS-VBA refuses it (`VBC09310`, `VBC09371`, or `VBC00001`) is reported by `ByValArgumentStaticSemantics`; see [**RD-VBAL §5.6.13.1** Argument Lists](rd-vbal.5.6.13.index-expressions.md). `VBC09328`, `VBC09329` and `VBC09330`, and `VBC09311` for an interface class that does not exist, are raised by `ImplementsSemantics`; see [**RD-VBAL §5.2.4.2**](rd-vbal.5.2.4.class-module-declarations.md) and [**§5.3.1.9**](rd-vbal.5.3.1.9.implemented-name-declarations.md).

## Other Compilation Errors

This specification refers to the following semantic compilation errors on other pages.

|Code|`VBCompileErrorId`|Condition|See|
|---|---|---|---|
|`VBC09301`|`AmbiguousName`|Within one tier of the project or global scope, a name resolves to more than one symbol of the project with the highest reference precedence, which is the earliest reference: members of two modules of the workspace (of a class module, only a public Enum or user-defined type and that Enum's members), or of two modules of one library, the `VBA` library included. Two libraries never tie: the name is the one referenced first. The reference must qualify the name. A declared type whose name ties this way is `VBC09311` instead.|[**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)|
|`VBC09302`|`VariableNotDefined`|An unresolved simple name. The static-semantics layer consumes the module's `ModuleDirectives` to decide whether such a name is a deferred `VBUnknownType` or this error.|[**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)|
|`VBC09303`|`DuplicateDeclaration`|A name is declared more than once within one module or procedure.|[**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)|
|`VBC09304`|`InvalidUseOfObject`|The `Nothing` literal where a value is expected (`n = Nothing`), and a conditional-compilation expression that is an object.|[**RD-VBAL §5.5.1.1** Static Semantics](rd-vbal.5.5.1.1.static-semantics.md)|
|`VBC09305`|`InvalidParamArrayUse`|A `ParamArray` parameter, bare or parenthesized, is the argument of a `ByRef` parameter of a procedure of the workspace's own, is written bare as an argument of a late-bound call, or is the target of `ReDim`, `ReDim Preserve` or `Erase`.|[**RD-VBAL §5.3.1.11** Procedure Invocation Argument Processing](rd-vbal.5.3.1.11.procedure-invocation-argument-processing.md)|
|`VBC09311`|`UserDefinedTypeNotDefined`|An unknown type should raise this error, and so does a `TypeOf ... Is` whose type is a name that binds no type (a variable's, a procedure's); a module or a project is `VBC09366`, `VBC09373` or `VBC09374` instead. Verbose diagnostic messages should help clarify its meaning.|[**RD-VBAL §2.4.2** Non-intrinsic Types](rd-vbal.2.4.2.non-intrinsic-types.md), [**RD-VBAL §5.6.16.7** Type Expressions](rd-vbal.5.6.16.constrained-expressions.md#56167-type-expressions)|

An appropriate compile-time error should be issued for a duplicate declaration and for an ambiguous name. The symbol resolver reports the error kind; the caller, which knows where the reference is, builds the located diagnostic.
