# RDCore Diagnostics

Every problem the RDCore platform reports carries a stable **code** and, through the LSP
`codeDescription` field, a link to its page here. See
[**RD-VBAL §2.6** Diagnostics](../specs/rd-vbal.2.6.diagnostics.md) for the definition of each code
family, and [**RD-VBAL §2.6.5** Diagnostics Pipeline](../specs/rd-vbal.2.6.5.diagnostics-pipeline.md)
for the pull pipeline.

|Family|Prefix|Raised by|
|---|---|---|
|[Syntax errors](../specs/rd-vbal.2.6.1.syntax-errors.md)|`VBC` (`VBC00001`–`VBC00999`)|the parser, walking the concrete syntax tree|
|[Semantic compilation errors](../specs/rd-vbal.2.6.2.semantic-compilation-errors.md)|`VBC` (`VBC09300`+)|the static semantics layer, walking the abstract syntax tree|
|[Runtime errors](../specs/rd-vbal.2.6.3.runtime-errors.md)|`VBR` / `VBA`|the runtime semantics layer (`VBR`) / a workspace `Err.Raise` (`VBA`)|
|[Rubberduck Core diagnostics](../specs/rd-vbal.2.6.4.rubberduck-core-diagnostics.md)|`RDC`|the `RDCore.Diagnostics` analyzers|

A diagnostic of the analyzers can be turned off by its code: see [Disabling a Diagnostic](../disabling-diagnostics.md).

## Stability

A code has a page here **as soon as the platform can emit it**.

Once published, a code is **not renumbered and not retired**: a workspace built against an older
release must still resolve its diagnostic links. The *content* of a page may evolve as the ideal set
of codes is narrowed down; the code and its abstract meaning do not.

Each page describes the condition in the abstract. The specifics of a particular occurrence (which
token, which literal, which type) are carried in the diagnostic's verbose detail, not in the code.

## Published codes

### Syntax errors

|Code|Title|Condition|
|---|---|---|
|[VBC00001](vbc00001.md)|Syntax error|A token the grammar cannot place|
|[VBC00042](vbc00042.md)|Numeric literal overflow|A literal outside the range of its type|
|[VBC00043](vbc00043.md)|Next without For|A `Next` statement ends no `For` loop|
|[VBC00044](vbc00044.md)|For without Next|A `For` loop is not ended before its procedure is|
|[VBC00045](vbc00045.md)|Loop without Do|A `Loop` statement ends no `Do` loop|
|[VBC00046](vbc00046.md)|Do without Loop|A `Do` loop is not ended before its procedure is|
|[VBC00047](vbc00047.md)|End If without block If|An `End If` statement ends no block `If`|
|[VBC00048](vbc00048.md)|Block If without End If|A block `If` is not ended before its procedure is|
|[VBC00049](vbc00049.md)|Else without If|An `Else` or an `ElseIf` statement belongs to no block `If`|
|[VBC00050](vbc00050.md)|Case without Select Case|A `Case` clause belongs to no `Select Case` statement|
|[VBC00051](vbc00051.md)|Select Case without End Select|A `Select Case` statement is not ended before its procedure is|
|[VBC00052](vbc00052.md)|End With without With|An `End With` statement ends no `With` block|
|[VBC00053](vbc00053.md)|Expected End With|A `With` block is not ended before its procedure is|
|[VBC00054](vbc00054.md)|Invalid outside procedure|A statement that runs is written in the declarations section of a module|
|[VBC00055](vbc00055.md)|Only comments may appear after End Sub, End Function, or End Property|A declaration or a statement is written after the first procedure of a module|
|[VBC00056](vbc00056.md)|An #ElseIf, #Else, or #EndIf must be preceded by an #If clause|A `#End If` ends no `#If` block|
|[VBC00057](vbc00057.md)|An #Else clause must be preceded by an #If|A `#Else` belongs to no block, or is the second of its block|
|[VBC00058](vbc00058.md)|An #ElseIf must be preceded by an #If or #ElseIf and followed by an #Else or #EndIf|A `#ElseIf` belongs to no block, or comes after its `#Else`|
|[VBC00059](vbc00059.md)|You must terminate the #If block with an #EndIf|A `#If` block is not ended|
|[VBC00060](vbc00060.md)|Expression nested too deeply|An expression is nested in more than 2,500 others|
|[VBC00061](vbc00061.md)|Output items not separated|Two things to print are written side by side, with nothing between them|
|[VBC00062](vbc00062.md)|Invalid in a Class or Module block|A line that only a module file has (`Attribute`, `VERSION`, `Option Private Module`) is written inside a block|
|[VBC00063](vbc00063.md)|Wend without While|A `Wend` statement ends no `While` loop|
|[VBC00064](vbc00064.md)|End Select without Select Case|An `End Select` statement ends no `Select Case` block|
|[VBC00065](vbc00065.md)|Statement invalid outside Type block|A declaration in a procedure has no name before its `As`|
|[VBC00066](vbc00066.md)|Statement invalid inside Type block|A line of a `Type` block is a name alone|
|[VBC00067](vbc00067.md)|Invalid inside Enum|A line of an `Enum` block is a number alone|
|[VBC00068](vbc00068.md)|Expected End Sub|A `Sub` is closed by `End Function`|

### Semantic compilation errors

|Code|Title|Condition|
|---|---|---|
|[VBC08001](vbc08001.md)|Blocked by the execution policy|A call or a statement of a category the execution policy halts, known before the run|
|[VBC09301](vbc09301.md)|Ambiguous name detected|An identifier names more than one declaration at one level of scope|
|[VBC09302](vbc09302.md)|Variable not defined|A name is used that no declaration defines, under Option Explicit|
|[VBC09303](vbc09303.md)|Duplicate declaration in current scope|A name is declared more than once at one level of scope|
|[VBC09304](vbc09304.md)|Invalid use of object|An object is used where a value of another kind is required|
|[VBC09305](vbc09305.md)|Invalid ParamArray use|A ParamArray passed to a ByRef parameter of your own code or to a late-bound call, or given to ReDim or Erase|
|[VBC09306](vbc09306.md)|Invalid ReDim|A ReDim re-dimensions a member of an object declared As Object|
|[VBC09307](vbc09307.md)|Expected array|LBound or UBound is asked the bounds of a variable that can never hold an array|
|[VBC09309](vbc09309.md)|Label not defined|A jump names a line label or line number the procedure does not define|
|[VBC09310](vbc09310.md)|Type mismatch|A value is of a type that cannot be let-coerced to the type it is used as|
|[VBC09311](vbc09311.md)|User-defined type not defined|A declared type is a name that does not resolve to a type|
|[VBC09312](vbc09312.md)|Exit Do not within Do...Loop|An Exit Do that is not inside a Do loop|
|[VBC09313](vbc09313.md)|Exit For not within For...Next|An Exit For that is not inside a For or For Each loop|
|[VBC09314](vbc09314.md)|Exit Function not allowed in Sub or Property|An Exit Function in a Sub, or a Property Let or Set|
|[VBC09315](vbc09315.md)|Exit Property not allowed in Function or Sub|An Exit Property in a Sub or a Function|
|[VBC09316](vbc09316.md)|Method or data member not found|A member is accessed on a type known not to have it|
|[VBC09317](vbc09317.md)|Invalid use of Me|Me is written where there is no object it could be|
|[VBC09318](vbc09318.md)|With expression outside With block|A leading-dot member has no enclosing With block|
|[VBC09319](vbc09319.md)|Duplicate label definition|A procedure defines the same line label or line number more than once|
|[VBC09320](vbc09320.md)|Inconsistent property accessors|A property's Get/Let/Set do not together describe one valid property|
|[VBC09321](vbc09321.md)|Argument required for Property Let or Property Set|A Let/Set declares no parameters at all|
|[VBC09322](vbc09322.md)|Event not defined|A RaiseEvent names an event the class module does not declare|
|[VBC09323](vbc09323.md)|Wrong number of arguments or invalid argument for event|A RaiseEvent's arguments do not match the event's parameters|
|[VBC09324](vbc09324.md)|Invalid type for WithEvents variable|Not a specific class with events, or the class of its own module|
|[VBC09325](vbc09325.md)|Invalid event name|An Event declaration whose name has an underscore|
|[VBC09326](vbc09326.md)|Invalid event handler|A procedure named for an event, with anything in it, is not a subroutine with a compatible parameter list|
|[VBC09327](vbc09327.md)|ByVal argument not allowed here|Not raised: a ByVal argument is the error MS-VBA reports (RD-VBAL §5.6.13.1)|
|[VBC09328](vbc09328.md)|Invalid Implements directive|The class itself, a repeat, an underscore in a public member, or overlapping interface prefixes|
|[VBC09329](vbc09329.md)|Object module needs to implement all members of its interface|A public member of the interface has no implemented name declaration|
|[VBC09330](vbc09330.md)|Invalid implemented member|An implemented name declaration of another kind, parameters or type than its member|
|[VBC09331](vbc09331.md)|Sub or Function not defined|A statement or a call the language the code is written in does not have|
|[VBC09332](vbc09332.md)|Exit Sub not allowed in Function or Property|An Exit Sub in a Function or a property|
|[VBC09333](vbc09333.md)|Variable required|An expression that is not a variable is where a statement requires one|
|[VBC09334](vbc09334.md)|Access not valid for the file mode|The Access clause of an Open is not one its For mode allows|
|[VBC09335](vbc09335.md)|Type-declaration character does not match declared data type|A name is written with the character of a type other than the one it was declared as|
|[VBC09336](vbc09336.md)|Private Enum and user defined types cannot be used in public members|A public member is declared with a private Enum, or in a class with a private type|
|[VBC09337](vbc09337.md)|Not allowed as a Public member of an object module|A class exposes a constant, fixed-length string, array, user-defined type or Declare|
|[VBC09338](vbc09338.md)|Cannot define a Public user-defined type within an object module|A class module declares a public Type|
|[VBC09339](vbc09339.md)|Argument not optional|A procedure that takes an argument is called without it|
|[VBC09340](vbc09340.md)|Expected Function or variable|A subroutine is used where a value is expected|
|[VBC09341](vbc09341.md)|Can't assign to read-only property|A property that can only be read is assigned with `Let`|
|[VBC09342](vbc09342.md)|Wrong number of arguments or invalid property assignment|A procedure is called with arguments it does not declare|
|[VBC09343](vbc09343.md)|LSet allowed only on strings and user-defined types|The target of an `LSet` statement is neither a `String` nor a user-defined type|
|[VBC09344](vbc09344.md)|RSet allowed only on strings|The target of an `RSet` statement is not a `String`|
|[VBC09345](vbc09345.md)|Invalid use of property|A property that can only be read is assigned with `Set`|
|[VBC09346](vbc09346.md)|Assignment to constant not permitted|A constant is assigned|
|[VBC09347](vbc09347.md)|Object required|A `Set` statement assigns to a variable that cannot hold an object|
|[VBC09348](vbc09348.md)|Named argument already specified|A call gives the same parameter two arguments|
|[VBC09349](vbc09349.md)|Named argument not found|A call names a parameter the procedure does not declare|
|[VBC09350](vbc09350.md)|Constant expression required|The value of a constant reads something that has no value until the code runs|
|[VBC09351](vbc09351.md)|Invalid data type for constant|The value of a constant is an object|
|[VBC09352](vbc09352.md)|Overflow|The value of a constant does not fit its type|
|[VBC09353](vbc09353.md)|Division by zero|The value of a constant divides by zero|
|[VBC09354](vbc09354.md)|Invalid qualifier|A member is accessed on a value that has no members|
|[VBC09355](vbc09355.md)|Function call on left-hand side of assignment must return Variant or Object|A call of a function is assigned|
|[VBC09356](vbc09356.md)|Wrong number of dimensions|An element of an array is selected by the wrong number of subscripts|
|[VBC09357](vbc09357.md)|Array already dimensioned|An array declared with fixed dimensions is given others|
|[VBC09358](vbc09358.md)|For control variable already in use|A loop is controlled by the variable of a loop it is nested in|
|[VBC09359](vbc09359.md)|Invalid Next control variable reference|A `Next` statement names a variable that is not the control variable of its loop|
|[VBC09360](vbc09360.md)|Can't assign to array|An array declared with fixed dimensions is assigned an array, or given to an array `Property Let`|
|[VBC09361](vbc09361.md)|ByRef argument type mismatch|A variable is passed to a `ByRef` parameter of another type|
|[VBC09362](vbc09362.md)|Type mismatch: array or user-defined type expected|A parameter declared as an array is given what is no array of its element type|
|[VBC09363](vbc09363.md)|Expected variable or procedure, not module|The name of a standard module is used by itself, as a value or a procedure|
|[VBC09364](vbc09364.md)|Expected Sub, Function, or Property|A call statement names a variable or a constant of the procedure, not a procedure|
|[VBC09365](vbc09365.md)|Range has no values|An array is declared with an upper bound less than its lower bound|
|[VBC09366](vbc09366.md)|A module is not a valid type|A declaration is typed with the name of a standard module|
|[VBC09367](vbc09367.md)|Invalid use of AddressOf operator|An `AddressOf` expression names a method of a class module, or of an object|
|[VBC09368](vbc09368.md)|Invalid use of New keyword|A variable is declared `As New` of a type that is no class, of a library's class that cannot be created, or `WithEvents`|
|[VBC09369](vbc09369.md)|Can't change data types of array elements|A `ReDim` gives an array elements of another type than it is declared with|
|[VBC09370](vbc09370.md)|Expected procedure, not variable|A call statement names a variable or a constant of a module, not a procedure|
|[VBC09371](vbc09371.md)|Array argument must be ByRef|An argument of an array parameter is written `ByVal`|
|[VBC09372](vbc09372.md)|Member already exists in an object module from which this object module derives|The code of a form declares something with the name of one of its controls, or of one of the form's own members|
|[VBC09373](vbc09373.md)|Automation type not supported in Visual Basic|A type is written with the name of a library's module, `Strings`|
|[VBC09374](vbc09374.md)|Expected user-defined type, not project|A type is written with the name of a project or a library, `VBA`|
|[VBC09375](vbc09375.md)|Invalid length for fixed-length string|A `String * n` is declared with a length under 1 or past 65526|
|[VBC09376](vbc09376.md)|Expected variable or procedure, not project|A project, `VBA`, is written where a value is|
|[VBC09377](vbc09377.md)|Expected variable or procedure, not enum type|An enumeration, `Color`, is written where a value is|
|[VBC09378](vbc09378.md)|With object must be user-defined type, Object, or Variant|A `With` block is about a value that has no members|
|[VBC09379](vbc09379.md)|For Each may only iterate over a collection object or an array|A `For Each` loop iterates a value that has no elements|
|[VBC09380](vbc09380.md)|Out of memory|A module declares more than 10,000 names at module level, or a fixed-size array of more elements than RD-VBA holds|
|[VBC09381](vbc09381.md)|User-defined type may not be passed ByVal|A parameter of a record is declared `ByVal`|
|[VBC09382](vbc09382.md)|Only user-defined types defined in public object modules can be coerced to or from a variant or passed to late-bound functions|A record is given to a `Variant`|
|[VBC09383](vbc09383.md)|There is no host application to evaluate the expression|A name in brackets, such as `[A1]`, names nothing that is declared|
|[VBC09384](vbc09384.md)|Only valid in object module|A standard module has a `Friend` procedure, a `WithEvents` variable, an `Implements` directive or an `Event`|
|[VBC09385](vbc09385.md)|Not a legal object name|A module is named with a keyword of the language, such as `Circle`|
|[VBC09386](vbc09386.md)|Name conflicts with existing module, project, or object library|A module is named as a library or a project that the project references, such as `Excel`|
|[VBC09387](vbc09387.md)|Duplicate Option statement|A module states an option directive more than once, such as `Option Explicit`|
|[VBC09391](vbc09391.md)|ParamArray must be declared as an array of Variant|A parameter is declared `ParamArray values`, with neither `()` nor a type|
|[VBC09392](vbc09392.md)|For Each control variable must be Variant or Object|A `For Each` loop over a `Collection` gives its items to a `String`|
|[VBC09393](vbc09393.md)|Invalid use of Null|The condition of a `#If` is `Null`|
|[VBC09394](vbc09394.md)|Invalid use of base class name|The code of a UserControl uses the name `UserControl` as a value|

### Runtime errors

|Code|Title|Condition|
|---|---|---|
|[VBR-0001](vbr-0001.md)|Application-defined or object-defined error|An error is raised with a number that has no message of its own, or by a member that cannot answer|
|[VBR00003](vbr00003.md)|Return without GoSub|A `Return` runs with no `GoSub` to return to|
|[VBR00005](vbr00005.md)|Invalid procedure call or argument|An argument is outside what a procedure accepts|
|[VBR00006](vbr00006.md)|Overflow|A result does not fit the type it is computed in or assigned to|
|[VBR00007](vbr00007.md)|Out of memory|The session's memory cannot hold an allocation|
|[VBR00009](vbr00009.md)|Subscript out of range|An index is outside the bounds of an array, or a collection has no such item|
|[VBR00010](vbr00010.md)|This array is fixed or temporarily locked|An array that is fixed-size or locked is resized or erased|
|[VBR00011](vbr00011.md)|Division by zero|A divisor is zero|
|[VBR00013](vbr00013.md)|Type mismatch|A value cannot be coerced to the type that is required|
|[VBR00014](vbr00014.md)|Out of string space|A string would be longer than the platform allows|
|[VBR00016](vbr00016.md)|Expression too complex|An expression is nested too deeply to evaluate|
|[VBR00017](vbr00017.md)|Can't perform requested operation|An operation is not possible in the state the session is in|
|[VBR00018](vbr00018.md)|User interrupt occurred|The program is interrupted|
|[VBR00020](vbr00020.md)|Resume without error|A `Resume` runs with no error to resume from|
|[VBR00028](vbr00028.md)|Out of stack space|The call stack is full, or a procedure has too many `GoSub`s pending|
|[VBR00035](vbr00035.md)|Sub or Function not defined|A call names a procedure that is not defined|
|[VBR00047](vbr00047.md)|Too many DLL application clients|A `Declare`d library has more clients than it supports|
|[VBR00048](vbr00048.md)|Error in loading DLL|A library named by a `Declare` cannot be loaded|
|[VBR00049](vbr00049.md)|Bad DLL calling convention|A `Declare`d procedure is called with a convention it does not have|
|[VBR00051](vbr00051.md)|Internal error|The interpreter has no implementation for what the program does. This is a gap in the platform, not an error of the program|
|[VBR00052](vbr00052.md)|Bad file name or number|A file number is not valid, or is not open|
|[VBR00053](vbr00053.md)|File not found|A file that is to be read or deleted does not exist|
|[VBR00054](vbr00054.md)|Bad file mode|An operation is not valid for the mode a file was opened in|
|[VBR00055](vbr00055.md)|File already open|A file is already open, or the file number is in use|
|[VBR00057](vbr00057.md)|Device I/O error|The device reported an input or output failure|
|[VBR00058](vbr00058.md)|File already exists|A file that is to be created already exists|
|[VBR00059](vbr00059.md)|Bad record length|A record is not the length the file was opened with|
|[VBR00061](vbr00061.md)|Disk full|There is no room left on the disk|
|[VBR00062](vbr00062.md)|Input past end of file|A read goes past the end of the file|
|[VBR00063](vbr00063.md)|Bad record number|A record number is not valid|
|[VBR00067](vbr00067.md)|Too many files|There are no file numbers left|
|[VBR00068](vbr00068.md)|Device unavailable|The device is not available|
|[VBR00070](vbr00070.md)|Permission denied|Access to a file or record is refused|
|[VBR00071](vbr00071.md)|Disk not ready|The drive is not ready|
|[VBR00074](vbr00074.md)|Can't rename with different drive|A file is renamed onto a different drive|
|[VBR00075](vbr00075.md)|Path/File access error|A path or file cannot be accessed as asked|
|[VBR00076](vbr00076.md)|Path not found|A path does not exist|
|[VBR00091](vbr00091.md)|Object variable or With block variable not set|An object is used that is not set to anything|
|[VBR00092](vbr00092.md)|For loop not initialized|A loop is run from the middle, or a `For Each` array was never dimensioned|
|[VBR00093](vbr00093.md)|Invalid pattern string|A `Like` pattern is not valid|
|[VBR00094](vbr00094.md)|Invalid use of Null|`Null` is used where it is not allowed.|
|[VBR00096](vbr00096.md)|Unable to sink events of object because the object is already firing events to the maximum number of event receivers that it supports|An object fires events to more receivers than it supports|
|[VBR00097](vbr00097.md)|Can not call friend function on object which is not an instance of defining class|A `Friend` member is called on an object that is not an instance of the class that defines it|
|[VBR00098](vbr00098.md)|A property or method call cannot include a reference to a private object, either as an argument or as a return value|A public call includes a reference to a private object|
|[VBR00321](vbr00321.md)|Invalid file format|A file's format is not valid|
|[VBR00322](vbr00322.md)|Can't create necessary temporary file|A temporary file the operation needs cannot be created|
|[VBR00325](vbr00325.md)|Invalid format in resource file|A resource file's format is not valid|
|[VBR00361](vbr00361.md)|Can't load or unload this object|`Load` or `Unload` is given an object that is no form|
|[VBR00364](vbr00364.md)|Object was unloaded|A form's `Form_Load` unloads it, under the use that loaded it|
|[VBR00380](vbr00380.md)|Invalid property value|A property is given a value it does not accept|
|[VBR00381](vbr00381.md)|Invalid property array index|A property array index is not valid|
|[VBR00382](vbr00382.md)|Set not supported at runtime|A property cannot be set at run time|
|[VBR00383](vbr00383.md)|Set not supported (read-only property)|A property is read-only|
|[VBR00385](vbr00385.md)|Need property array index|A property array needs an index|
|[VBR00387](vbr00387.md)|Set not permitted|Setting this property is not permitted|
|[VBR00393](vbr00393.md)|Get not supported at runtime|A property cannot be read at run time|
|[VBR00394](vbr00394.md)|Get not supported (write-only property)|A property is write-only|
|[VBR00401](vbr00401.md)|Can't show non-modal form when modal form is displayed|A form is shown modeless while a modal form is displayed|
|[VBR00402](vbr00402.md)|Must close or hide topmost modal form first|A form is hidden while a modal form is displayed over it|
|[VBR00405](vbr00405.md)|Unable to show modal form within this context|The modal form is shown modal again|
|[VBR00422](vbr00422.md)|Property not found|A property is not found|
|[VBR00423](vbr00423.md)|Property or method not found|A property or method is not found|
|[VBR00424](vbr00424.md)|Object required|An object is required where a value is given|
|[VBR00429](vbr00429.md)|ActiveX component can't create object|An ActiveX component cannot create the object|
|[VBR00430](vbr00430.md)|Class does not support Automation or does not support expected interface|A class does not support Automation or the interface expected|
|[VBR00432](vbr00432.md)|File name or class name not found during Automation operation|A file or class name is not found during an Automation operation|
|[VBR00438](vbr00438.md)|Object doesn't support this property or method|An object does not have the property or method|
|[VBR00440](vbr00440.md)|Automation error|An Automation operation failed|
|[VBR00442](vbr00442.md)|Connection to type library or object library for remote process has been lost. Press OK for dialog to remove reference.|The connection to a type library or object library is lost|
|[VBR00443](vbr00443.md)|Automation object does not have a default value|An Automation object has no default value|
|[VBR00444](vbr00444.md)|Method not applicable in this context|A form's `Controls.Remove` is given a control its designer declared|
|[VBR00445](vbr00445.md)|Object doesn't support this action|An object does not support the action|
|[VBR00446](vbr00446.md)|Object doesn't support named arguments|An object does not support named arguments|
|[VBR00447](vbr00447.md)|Object doesn't support current locale setting|An object does not support the current locale setting|
|[VBR00448](vbr00448.md)|Named argument not found|A named argument is not found|
|[VBR00449](vbr00449.md)|Argument not optional|A required argument is not given|
|[VBR00450](vbr00450.md)|Wrong number of arguments or invalid property assignment|The number of arguments is wrong, or a property assignment is invalid|
|[VBR00451](vbr00451.md)|Property let procedure not defined and property get procedure did not return an object|A `Property Let` is not defined and the `Property Get` did not return an object|
|[VBR00452](vbr00452.md)|Invalid ordinal|An ordinal is not valid|
|[VBR00453](vbr00453.md)|Specified DLL function not found|A function named by a `Declare` is not found in the library|
|[VBR00454](vbr00454.md)|Code resource not found|A code resource is not found|
|[VBR00455](vbr00455.md)|Code resource lock error|A code resource cannot be locked|
|[VBR00457](vbr00457.md)|This key is already associated with an element of this collection|A key is already used by an element of the collection|
|[VBR00458](vbr00458.md)|Variable uses an Automation type not supported in Visual Basic|A variable uses an Automation type that Visual Basic does not support|
|[VBR00459](vbr00459.md)|Object or class does not support the set of events|An object or class does not support the set of events|
|[VBR00460](vbr00460.md)|Invalid clipboard format|A clipboard format is not valid|
|[VBR00461](vbr00461.md)|Method or data member not found|A method or data member is not found|
|[VBR00462](vbr00462.md)|The remote server machine does not exist or is unavailable|The remote server machine does not exist or is unavailable|
|[VBR00463](vbr00463.md)|Class not registered on local machine|A class is not registered on the local machine|
|[VBR00481](vbr00481.md)|Invalid picture|A picture is not valid|
|[VBR00482](vbr00482.md)|Printer error|A printer error occurred|
|[VBR00521](vbr00521.md)|Can't open Clipboard|The clipboard cannot be read or written, because another program holds it|
|[VBR00735](vbr00735.md)|Can't save file to TEMP|A file cannot be saved to the temporary directory|
|[VBR00744](vbr00744.md)|Search text not found|The text searched for is not found|
|[VBR00746](vbr00746.md)|Replacements too long|The replacement text is too long|
|[VBR50001](vbr50001.md)|Nobody to answer|A program run unattended opens a dialog or leaves a form loaded, or the client that shows its dialogs declines one (untrappable; RD-VBA's own run-time errors are VBR50000-50999)|
|[VBR50002](vbr50002.md)|Unusable dialog answer|The client that shows a program's dialogs answers one with what it can't be answered with, or can't be reached (untrappable)|
|[VBR50003](vbr50003.md)|Blocked by the execution policy|A call or a statement of a category the execution policy halts (untrappable)|
|[VBR50004](vbr50004.md)|Argument that a library in another process can't use|An address from `VarPtr` or `StrPtr` is passed by value to a library that runs in the external host, a value such as `Null` is passed by value to an `As Any` parameter, or a `Declare` has an argument or a result no library function can take or return|

### Rubberduck Core diagnostics

|Code|Title|Condition|
|---|---|---|
|[RDC00101](rdc00101.md)|Implicit declarations enabled|A module that does not state Option Explicit|
|[RDC00102](rdc00102.md)|Implicit non-default array base|A module that states Option Base 1|
|[RDC00103](rdc00103.md)|Implicit type declarations enabled|A Def&lt;Type&gt; directive|
|[RDC00104](rdc00104.md)|Implicit ByRef modifier|A parameter that states neither ByRef nor ByVal|
|[RDC00105](rdc00105.md)|Implicit Public member|A member that states no access modifier|
|[RDC00106](rdc00106.md)|Implicit Variant declaration|A variable or parameter declared without a type|
|[RDC00107](rdc00107.md)|Implicit Variant return type|A function declared without a return type|
|[RDC00112](rdc00112.md)|Implicit narrowing conversion|A value converted implicitly into a type that holds less of it|
|[RDC00114](rdc00114.md)|Implicit array declaration|A `ReDim` that declares the array it re-dimensions|
|[RDC00115](rdc00115.md)|Implicit result local|A function that reads its own return value, as the local variable it implicitly is|
|[RDC00116](rdc00116.md)|Implicit For step|A For loop that states no Step, under the convention that writes Step 1|
|[RDC00117](rdc00117.md)|Implicit constant type|A constant with no As clause and no type character|
|[RDC00118](rdc00118.md)|Variant form of a String function|`Left` and the like, which return a Variant where their `$` form returns a String|
|[RDC00119](rdc00119.md)|Implicit default member access|An object of a known class used as a value, or assigned one without `Set`, through a default member the code does not name|
|[RDC00120](rdc00120.md)|Implicit unbound default member access|An `Object` used as a value, or assigned one without `Set`: its default member is known only at run time|
|[RDC00121](rdc00121.md)|Indexed default member access|An argument list given to an object of a known class, which its default member takes|
|[RDC00122](rdc00122.md)|Indexed unbound default member access|An argument list given to an `Object`: its default member is known only at run time|
|[RDC00123](rdc00123.md)|Bang notation|`b!key`: a name given as a `String` to the default member|
|[RDC00124](rdc00124.md)|Unbound bang notation|`v!key` of an `Object`: its default member is known only at run time|
|[RDC00125](rdc00125.md)|Suspicious Let assignment|An object assigned to an object without `Set`|
|[RDC00126](rdc00126.md)|Indexed recursive default member access|An argument list given through a default member that takes none, to the default member of what it returns|
|[RDC00127](rdc00127.md)|Recursive bang notation|`b!key` through a default member that takes none, to the default member of what it returns|
|[RDC00128](rdc00128.md)|Undeclared variable|A variable that no statement declares, in a module with no `Option Explicit`|
|[RDC00201](rdc00201.md)|Integer data type declaration|An As Integer clause or a % type character|
|[RDC00202](rdc00202.md)|Module-scope Dim declaration|A module-level variable declared with Dim|
|[RDC00203](rdc00203.md)|Multiline parameter declaration|One parameter declared over several lines|
|[RDC00204](rdc00204.md)|Multiple declarations|A statement that declares several names|
|[RDC00205](rdc00205.md)|Misleading ByRef parameter|ByRef on the value parameter of a property Let or Set|
|[RDC00206](rdc00206.md)|Not all code paths return a value|A function or property getter with a code path that does not assign its return value|
|[RDC00207](rdc00207.md)|IsMissing that is always False|IsMissing of a parameter that is not a Variant, or an Optional Variant with a default value|
|[RDC00208](rdc00208.md)|Shadowed declaration|A local or a parameter named like a member of the module, of another module, or of a library|
|[RDC00209](rdc00209.md)|Boolean assigned in If…Else|An If…Else that assigns True in one branch and False in the other to the same variable|
|[RDC00210](rdc00210.md)|Stop statement|A Stop statement|
|[RDC00211](rdc00211.md)|On Error GoTo -1|An On Error GoTo -1 statement|
|[RDC00212](rdc00212.md)|Unrestored On Error Resume Next|An On Error Resume Next that no On Error GoTo follows in its procedure|
|[RDC00213](rdc00213.md)|Line continuation between keywords|A keyword of two words, such as `End If`, split over several lines|
|[RDC00214](rdc00214.md)|Procedure can be written as a function|A `Sub` that gives its result back through its only `ByRef` parameter|
|[RDC00215](rdc00215.md)|Self-assigned declaration|A variable declared `As New`|
|[RDC00216](rdc00216.md)|Function result discarded|A `Function` of the project called as a statement|
|[RDC00217](rdc00217.md)|Function result always discarded|A `Function` that every call of the project calls as a statement|
|[RDC00218](rdc00218.md)|IsMissing of a Variant that is not Optional|IsMissing of a required Variant parameter, or of a Variant variable|
|[RDC00219](rdc00219.md)|Unreachable Case|A `Case` or `Case Else` block that no value of the selector reaches|
|[RDC00220](rdc00220.md)|ParamArray ignores Option Base|A `ParamArray` parameter in a module that states `Option Base 1`|
|[RDC00221](rdc00221.md)|VBA.Array ignores Option Base|A call of `VBA.Array` in a module that states `Option Base 1`|
|[RDC00222](rdc00222.md)|Unhandled error in an event handler|An event handler with no `On Error` statement that handles errors|
|[RDC00302](rdc00302.md)|Obsolete Call statement|A call statement written with the Call keyword|
|[RDC00303](rdc00303.md)|Obsolete comment syntax|A comment written with the Rem keyword|
|[RDC00304](rdc00304.md)|Obsolete error syntax|An Error statement|
|[RDC00305](rdc00305.md)|Obsolete Global modifier|A declaration with the Global modifier|
|[RDC00306](rdc00306.md)|Obsolete Let statement|An assignment written with the Let keyword|
|[RDC00307](rdc00307.md)|Obsolete type hint|A name written with a type-declaration character|
|[RDC00308](rdc00308.md)|Obsolete While…Wend|A loop written While…Wend|
|[RDC00309](rdc00309.md)|Obsolete On Local Error statement|An error handler set with On Local Error|
|[RDC00310](rdc00310.md)|Redundant ByVal argument|An argument written `ByVal` for a parameter that is `ByVal` already|
|[RDC00311](rdc00311.md)|Early binding opportunity|`CreateObject` of a class that a referenced library declares|
|[RDC00312](rdc00312.md)|Empty string literal|The literal `""`, where `vbNullString` says the same by name|
|[RDC00313](rdc00313.md)|Redundant Step 1|A For loop that states Step 1|
|[RDC00314](rdc00314.md)|Redundant ByRef modifier|A parameter that states ByRef, under the convention that leaves it unwritten|
|[RDC00315](rdc00315.md)|Redundant module option|A module that states Option Base 0 or Option Compare Binary|
|[RDC00318](rdc00318.md)|Obsolete vbObjectError|The `VBA` library's `vbObjectError`, which code that runs only on RD-VBA does not need|
|[RDC00319](rdc00319.md)|Property accessor order|The accessors of a property that are not written as Get, Let, Set|
|[RDC00404](rdc00404.md)|Invalid annotation|An annotation written where it annotates nothing it applies to|
|[RDC00405](rdc00405.md)|Implementations should be private|A Public implementation of an interface member or handler of an event|
|[RDC00407](rdc00407.md)|Unmatched event handler|An empty handler that does not match its event, and that nothing calls|
|[RDC00408](rdc00408.md)|Underscore in a public class member|A public member of a class module with an underscore in its name|
|[RDC00409](rdc00409.md)|Public field|A `Public` variable of a class module|
|[RDC00410](rdc00410.md)|Default instance in its own class|The code of a predeclared class naming its own default instance|
|[RDC00411](rdc00411.md)|Code in a class implemented as an interface|A class that another class implements, with a statement in a member|
|[RDC00412](rdc00412.md)|Control used outside its form|A control of a form, used by code in another module|
|[RDC00413](rdc00413.md)|Module variable used in one procedure|A variable of the module that only one procedure uses|
|[RDC00416](rdc00416.md)|Module annotation has a short form|A `'@ModuleDescription` or `'@IgnoreModule` of a block's module, written `'@Description` or `'@Ignore` above the block's header|
|[RDC00417](rdc00417.md)|Folder annotation not the file's folder|A `'@Folder` that does not name the file's folder under the project's root|
|[RDC00418](rdc00418.md)|Ignore annotation names no diagnostic|An argument of `'@Ignore` or `'@IgnoreModule` that suppresses nothing|
|[RDC00419](rdc00419.md)|Unrecognized annotation|An annotation that nothing the platform loads declares|
|[RDC00420](rdc00420.md)|Duplicated annotation|An annotation written twice for one module, procedure or variable|
|[RDC00421](rdc00421.md)|Annotation in an incompatible kind of module|An annotation in a kind of module it does not apply to|
|[RDC00422](rdc00422.md)|Missing annotation argument|An annotation with no argument for a required parameter|
|[RDC00423](rdc00423.md)|Superfluous annotation argument|An annotation with more arguments than its parameters take|
|[RDC00424](rdc00424.md)|Annotation argument of the wrong kind|An argument that is not of the kind its parameter takes|
|[RDC00425](rdc00425.md)|Text after an annotation|Text that is not an argument, after an annotation with no colon to start a comment|
|[RDC00426](rdc00426.md)|Renamed Text member|`.Text` on a `TextBox`, `ComboBox` or `ListBox` of RDForms, whose text is its `Value`|
|[RDC00427](rdc00427.md)|Member that VB6's form or control does not have|A member RDForms adds to a VB6 form or control, used on a form that is not ported|
|[RDC01001](rdc01001.md)|Use meaningful identifier names|A name too short, ending with a digit, or without a vowel|
|[RDC01002](rdc01002.md)|Hungarian notation|A name that begins with a prefix that states its type|
|[RDC01003](rdc01003.md)|Empty If block|An `If` or `ElseIf` branch with no statement|
|[RDC01004](rdc01004.md)|Empty code block|An `Else`, `Case`, `Do`, `For`, `For Each` or `While` block with no statement|
|[RDC01005](rdc01005.md)|Hosted document code|The code of an Excel, Word or Access document, which RD-VBA does not host: move it into a class that automates the application|
|[RDC01006](rdc01006.md)|Unsupported document module|A document of a host RD-VBA does not know, or a `.doccls` the project says nothing of|
|[RDC01007](rdc01007.md)|Host library not referenced|A document module or a form whose library the project does not reference|
|[RDC01008](rdc01008.md)|Native call reachable on every platform|A `Declare` that no `#If` on the platform constants guards, and a call of one compiled where it is not declared|
|[RDC01009](rdc01009.md)|Empty procedure|A procedure with no statement|
|[RDC01010](rdc01010.md)|Empty module|A module that declares nothing|
|[RDC01011](rdc01011.md)|Variable not used|A variable nothing reads|
|[RDC01012](rdc01012.md)|Variable not assigned|A variable read and never assigned|
|[RDC01013](rdc01013.md)|Parameter not used|A parameter nothing in its procedure refers to|
|[RDC01014](rdc01014.md)|Assigned ByVal parameter|A `ByVal` parameter its procedure assigns|
|[RDC01015](rdc01015.md)|Constant not used|A constant nothing refers to|
|[RDC01016](rdc01016.md)|Line label not used|A line label no jump names|
|[RDC01017](rdc01017.md)|Write-only property|A public property with no `Property Get`|
|[RDC01018](rdc01018.md)|Keyword used as a member name|An Enum member or a member of a user-defined type named with a keyword|
|[RDC01019](rdc01019.md)|Win64 is a bitness test|A directive that reads `Win64`, which is `1` on a 64-bit Mac too|
|[RDC01020](rdc01020.md)|Undefined conditional constant|A directive that reads a constant nothing defines, which is `0`|
|[RDC01021](rdc01021.md)|Unassigned variable usage|A local variable read where nothing has assigned it|
|[RDC01022](rdc01022.md)|Assignment not used|A value assigned to a variable that nothing reads|
|[RDC01023](rdc01023.md)|Parameter can be passed by value|A parameter passed by reference that its procedure never changes|
|[RDC01024](rdc01024.md)|Default project name|A project named `VBAProject`, the name MS-VBA gives a new project|
|[RDC01025](rdc01025.md)|Procedure not used|A procedure or a property that no code calls|
|[RDC01026](rdc01026.md)|Code left out by conditional compilation|A branch of a `#If` block that the constants leave out|
|[RDC01027](rdc01027.md)|Trusted library called in the external host|A `Declare` of a trusted library that the program calls in the external host all the same|
|[RDC01029](rdc01029.md)|LongPtr depends on the bitness|A returned `LongPtr` given to a `Long`, a `LongLong` or a `Variant`: a `LongLong` in 64-bit, a `Long` in 32-bit|
|[RDC11005](rdc11005.md)|Bitwise operator|A logical operator given numbers, which works on their bits|
|[RDC11006](rdc11006.md)|Ambiguous concatenation|Two `String` values, or a `String` and `Empty`, joined with `+`|
|[RDC11010](rdc11010.md)|Unresolved late-bound member access|A member of an `Object` that no class it can be of has: error 438 when it runs|
|[RDC11011](rdc11011.md)|Variant number compared with a Variant String|The number is less, whatever the values|
|[RDC11012](rdc11012.md)|Set of a call that always fails|A function whose default member has no Property Set, as the target of a Set|
|[RDC11013](rdc11013.md)|Variant compared with a String as text|MS-VBA compares their text, where MS-VBAL specifies a type mismatch|
|[RDC11014](rdc11014.md)|Case Is compared in the selector's type|MS-VBA converts the value first, where MS-VBAL states the comparison as an expression|
|[RDC11015](rdc11015.md)|Object with no default member used as a value|MS-VBA raises 438 (91 for Nothing), where MS-VBAL specifies a compile error|
|[RDC11016](rdc11016.md)|Empty or Null assigned to an array|Compiles, and raises a type mismatch whenever it runs|
|[RDC11017](rdc11017.md)|Like pattern MS-VBA matches otherwise than specified|A `[]`, a `[!]`, or an invalid list|
|[RDC11018](rdc11018.md)|Integer arithmetic of Abs, Int or Fix that can overflow|MS-VBA types the call as its argument, where MS-VBAL declares a Variant|
|[RDC11019](rdc11019.md)|Type character ignored on a function of the library|`Len$`, `CVar$`: MS-VBAL makes the name invalid, MS-VBA ignores the character|
|[RDC11020](rdc11020.md)|Variant String that is no number, compared with a number|MS-VBA ranks the String above it, where MS-VBAL specifies a type mismatch|
|[RDC11021](rdc11021.md)|Constant of a procedure valued with Len|MS-VBA accepts it there, and refuses it in a module|
|[RDC11022](rdc11022.md)|ReDim of a variable declared implicitly|The specification and VB6 re-dimension it, MS-VBA refuses it (Invalid ReDim)|
|[RDC11023](rdc11023.md)|Procedure MS-VBA refuses as too large|More than 5,000 statements, which RD-VBA runs and MS-VBA refuses (Procedure too large)|
|[RDC11024](rdc11024.md)|Implements in a document module|MS-VBAL forbids it in an extension module, MS-VBA compiles it|
|[RDC11025](rdc11025.md)|Array given a second empty argument list|`f()()`, which MS-VBAL makes invalid, MS-VBA compiles and fails with 9 when it runs|
|[RDC11026](rdc11026.md)|Public variable of an object passed ByRef as a copy|MS-VBAL passes the variable, MS-VBA a copy|
|[RDC11027](rdc11027.md)|String compared with a number as a Double|MS-VBA compares the two as Doubles, where MS-VBAL compares them in the number's type|
|[RDC11028](rdc11028.md)|New of a class that is never created|`New ErrObject` compiles, and fails with -2147221164 when it runs|
|[RDC11029](rdc11029.md)|Public variable of an object passed late as a copy|What a procedure called late assigns to it is not written back|
|[RDC11030](rdc11030.md)|Jump into a For loop|MS-VBAL raises error 92 at its `Next`, MS-VBA only for a `For Each` or a `Variant` counter|
|[RDC11031](rdc11031.md)|True value that is not -1|`#Const DEV = 1`, then `#If Not DEV`: `Not 1` is `-2`, which is `True`|
|[RDC11032](rdc11032.md)|For Each variable read after the loop ran out|MS-VBA leaves it Empty or Nothing, where MS-VBAL says it keeps the last element|
|[RDC11033](rdc11033.md)|Reserved name that MS-VBA accepts|An Enum member named `Date`, `DoEvents` or `CDec`: MS-VBA compiles it, MS-VBAL reserves the name|
|[RDC11034](rdc11034.md)|Name that MS-VBA refuses|A declaration named `Local`, or an Enum member named `Name`: MS-VBAL allows the name, MS-VBA refuses it|
|[RDC11035](rdc11035.md)|Collection set to Nothing inside its own For Each loop|RD-VBA leaves it as it is while the loop runs; MS-VBA destroys it, and the loop ends|
|[RDC11036](rdc11036.md)|Negative line number|A line number below 0, or a jump to one: MS-VBA compiles it, MS-VBAL has no such line number|
|[RDC11037](rdc11037.md)|Non-breaking space in a name|A declared name with a U+00A0 in it: MS-VBA compiles it, no MS-VBAL identifier has one|
|[RDC11039](rdc11039.md)|Function called whatever the IIf condition|A `Function` or `Property Get` in the `TruePart` or `FalsePart` of `IIf`, which runs whatever the condition|
|[RDC11040](rdc11040.md)|Str of a number between -1 and 1|MS-VBA writes no zero before the decimal point, where MS-VBAL writes one|
|[RDC11041](rdc11041.md)|Str of an Error value|MS-VBA raises a type mismatch, where MS-VBAL returns the text of the error|
|[RDC11042](rdc11042.md)|Write # of a number between -1 and 1|MS-VBA writes no zero before the decimal point, where MS-VBAL writes one|
|[RDC11043](rdc11043.md)|Object assigned with Let to a Variant property|An object given to a property whose value parameter is a `Variant`: MS-VBA passes the object, MS-VBAL its default member's value|
|[RDC11044](rdc11044.md)|LSet of a record that holds a variable-length String|MS-VBAL allows it, and MS-VBA refuses it with a type mismatch|
|[RDC11045](rdc11045.md)|Let through a default member with no Property Let|`total = 5` compiles in RD-VBA, where MS-VBA refuses it|
|[RDC11046](rdc11046.md)|Let through a Variant property or function|RD-VBA assigns the returned object's default member, as MS-VBA does, where MS-VBAL raises 451 or 450|
|[RDC11047](rdc11047.md)|Object assigned with Let to an object property|An object given with `Let` to a property whose value parameter is a class or `Object`: MS-VBA passes the object, MS-VBAL makes it a type mismatch|
|[RDC11048](rdc11048.md)|Late-bound call of a Friend member|RD-VBA runs it, as MS-VBAL has it, where MS-VBA raises error 438|
|[RDC11049](rdc11049.md)|Single-line If with no statement|`If x Then:` with nothing after the colon: VB6 and MS-VBA run it as an `If` that does nothing, MS-VBAL gives the line no reading|
|[RDC11050](rdc11050.md)|Let to an object with no default member|A value assigned to an object of a class with no default member: VBA compiles it, and raises error 438 (91 for `Nothing`) every time it runs|
|[RDC11051](rdc11051.md)|Set to an incompatible class|`Set shape = item`, no object of `item`'s class an object of `shape`'s or of a class that implements it: VBA compiles it, and raises error 13 every time it runs with an object|
|[RDC11052](rdc11052.md)|Argument of an incompatible class|`Draw item`, no object of `item`'s class an object of the parameter's class or of a class that implements it: VBA compiles it, and raises error 13 every time it is made with an object|
|[RDC11053](rdc11053.md)|Member not on the declared interface|A member that an extensible class of a library does not declare (`cell.Vlaue` of a `Range`): looked up when the code runs|
|[RDC11054](rdc11054.md)|Module named with a reserved identifier|A module named `Shared` or `Circle`: MS-VBAL says a module's name should not be a reserved identifier, and Office VBA's editor does not import it|
|[RDC11055](rdc11055.md)|Place of a With block freed inside the block|`Erase f` or `a(0) = r` where a block is on an element of a dynamic array in it: MS-VBA raises no error and keeps reading the freed place|
|[RDC11056](rdc11056.md)|Argument of a constant-only parameter not constant|Text a library runs as a command, such as SQL, built from a value: write it as a `Const`, and give the values as parameters|
|[RDC11057](rdc11057.md)|Late-bound call of an accessor that is not accessible|A `Private` accessor run from outside its class, or a `Friend` one from another project, of a property with a `Public` one: MS-VBA runs it, MS-VBAL does not make it accessible|
|[RDC11059](rdc11059.md)|Parentheses do not protect a Declare's String|`GetWindowsDirectoryA (s), 260`: what the function writes is given back to `s`, as without the parentheses|
|[RDC11060](rdc11060.md)|ByVal String of a Declare is given back|`Declare Function F Lib "x" (ByVal s As String)`: the function may still write to a `String` variable given to `s`|
|[RDC11061](rdc11061.md)|ByVal Variant given to an As Any parameter|`F ByVal v`, `v` a `Variant`: MS-VBA gives the library the `Variant`'s type number, RD-VBA its value|
|[RDC20001](rdc20001.md)|Edit not applied to the waiting program|Made while it waits in the debugger, which can't go on with it|
|[RDC30001](rdc30001.md)|No entry point|`rdc run` or `rdc build` of a workspace with no `Sub Main`, an entry point the `.rdproj` names that nothing declares, or a library|
|[RDC30002](rdc30002.md)|More than one entry point|`rdc run` or `rdc build` of a workspace where more than one entry point answers (a `Sub Main` in more than one standard module, more than one script, or a name that is a script's module and a procedure), and the `.rdproj` does not say which|
|[RDC31001](rdc31001.md)|Circular reference of projects|A project that references itself, directly or through the projects it references|
|[RDC31003](rdc31003.md)|Project file cannot be read|A `.rdproj` that is not JSON, or has a member that is not what the format says: each module is analyzed alone, and says why|
|[RDC31004](rdc31004.md)|Library reference cannot be loaded|A library in the `References` of a `.rdproj` that the platform cannot load: its types are unknown to the project's code. Fixes: use a library of a near name, or remove the reference|

---
[ACCUEIL](../index.fr.md) • [HOME](../index.md) | ℹ️ [BIENVENUE](../introduction.fr.md) • [WELCOME](../introduction.md) | 🧩 [BÂTISSONS](../getting-started.fr.md) • [BUILD](../getting-started.md) | [**RD-VBAL**](../specs/rd-vbal.md) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)
