using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Diagnostics;

// the Rubberduck Core diagnostics: the RDC codes, which the core extension's analyzers report, distinct from the language's VBC, VBR and VBA errors. The value is
// the number of the code (RDCoreDiagnosticIds.ToCode).
// a member with an explicit value is published: an analyzer reports it, and its documentation page exists, so its value is the code older builds link to and
// is never changed. A member without one is only reserved, and takes the value after the one above it until it is published, which is when it is given its own.
public enum RDCoreDiagnosticId
{
    // TODO sort and categorize, then carve in stone.
    /*
     * [0]: Tokenization & parsing pass
     * [000]: IParseTree traversals
     * [0000]: Symbol traversals
     * [00000]: Execution pass
    */


    SyntaxError = 1,
    SllFailure = 3,

    ImplicitDeclarationsEnabled = 101, // [RD2:OptionExplicitInspection]
    ImplicitNonDefaultArrayBase = 102, // [RD2: OptionBaseInspection]
    ImplicitTypeDeclarationsEnabled = 103, // [Type]Def
    ImplicitByRefModifier = 104,
    ImplicitPublicMember = 105,
    ImplicitVariantDeclaration = 106,
    ImplicitVariantReturnType = 107,

    ImplicitStringCoercion = 108,
    ImplicitNumericCoercion = 109,
    ImplicitLetCoercion = 110,
    ImplicitDateSerialConversion = 111,
    ImplicitNarrowingConversion = 112, // a value converted into a type that holds less of it, with no conversion function to say so
    ImplicitWideningConversion = 113,
    ImplicitArrayDeclaration = 114, // a ReDim whose name matches nothing declares the array it re-dimensions: a Dim before it says so
    ImplicitResultLocal = 115, // a function reading its own result variable, as the local it implicitly is: an explicit local says so
    ImplicitForStep = 116, // a For loop with no Step, under the convention that writes Step 1
    ImplicitConstantType = 117, // a Const with no As and no type character: its type is the one the reader works out from its value
    VariantStringFunction = 118, // [RD2:UntypedFunctionUsageInspection] Left(s, 1) returns a Variant: Left$ is the same function returning a String
    ImplicitDefaultMemberAccess = 119, // an object of a known class used as a value, or assigned one without Set: its default member, not named
    ImplicitUnboundDefaultMemberAccess = 120, // an Object used as a value, or assigned one without Set: its default member is known only at run time
    IndexedDefaultMemberAccess = 121, // an argument list given to an object of a known class: its default member takes it, not named
    IndexedUnboundDefaultMemberAccess = 122, // an argument list given to an Object: its default member is known only at run time
    BangNotation = 123, // b!key: the default member of a known class given the name as a String
    UnboundBangNotation = 124, // v!key of an Object: its default member is known only at run time
    SuspiciousLetAssignment = 125, // an object assigned to an object without Set: default member to default member, where Set was likelier meant
    IndexedRecursiveDefaultMemberAccess = 126, // an argument list given to an object of a known class that goes through more than one default member
    RecursiveBangNotation = 127, // b!key of a known class that goes through more than one default member
    UndeclaredVariable = 128, // [RD2: UndeclaredVariableInspection] a name that matches nothing, which declares a local where it is first used, with no Option Explicit

    IntegerDataTypeDeclaration = 201,
    ModuleScopeDimDeclaration = 202,
    MultilineParameterDeclaration = 203,
    MultipleDeclarations = 204,
    MisleadingByRefParameter = 205, // property let/set value parameter is always passed ByVal
    NotAllPathsReturnValue = 206, // [RD2:NonReturningFunctionInspection], but for any path that does not assign the return value, not only when none does
    IsMissingAlwaysFalse = 207, // [RD2:IsMissingOnInappropriateArgumentInspection] IsMissing of a parameter that is no Variant, or an Optional Variant with a default
    ShadowedDeclaration = 208, // [RD2:ShadowedDeclarationInspection] a local or a parameter named like a member of the module, of another module or of a library
    BooleanAssignedInIfElse = 209, // If c Then x = True Else x = False: x = c says the same
    StopStatement = 210, // Stop: the program is suspended there, as at a breakpoint
    OnErrorGoToMinusOne = 211, // On Error GoTo -1: ends the error being handled, which MS-VBAL does not document and MS-VBA compiles
    UnrestoredOnErrorResumeNext = 212, // On Error Resume Next that no On Error GoTo follows in its procedure
    LineContinuationBetweenKeywords = 213, // [RD2:LineContinuationBetweenKeywordsInspection] End _ / If: a line continuation between the words of a keyword
    ProcedureCanBeWrittenAsFunction = 214, // [RD2:ProcedureCanBeWrittenAsFunctionInspection] a Sub whose only ByRef parameter is assigned: its result
    SelfAssignedDeclaration = 215, // [RD2:SelfAssignedDeclarationInspection] a variable declared As New, created when first used
    FunctionReturnValueDiscarded = 216, // [RD2:FunctionReturnValueDiscardedInspection] a Function of the project called as a statement: the value it returns is discarded
    FunctionReturnValueAlwaysDiscarded = 217, // [RD2:FunctionReturnValueAlwaysDiscardedInspection] a Function that every call of the project calls as a statement: it can be a Sub
    IsMissingOfAVariantThatIsNotOptional = 218, // [RD2:IsMissingOnInappropriateArgumentInspection, IsMissingWithNonArgumentParameterInspection] a required Variant parameter, or a Variant variable
    UnreachableCase = 219, // [RD2:UnreachableCaseInspection] a Case block, or the Case Else, that the Cases before it leave no value of the selector for
    ParamArrayIgnoresOptionBase = 220, // [RD2:InconsistentParamArrayBaseInspection] a ParamArray parameter in a module with Option Base 1: it is 0-based
    QualifiedArrayIgnoresOptionBase = 221, // [RD2:InconsistentArrayBaseInspection] a call of VBA.Array in a module with Option Base 1: it is 0-based
    UnhandledErrorInEventHandler = 222, // an event handler with no On Error statement that handles errors: an error that leaves it ends the program

    ObsoleteCallingConvention = 301,
    ObsoleteCallStatement = 302,
    ObsoleteCommentSyntax = 303, // Rem, outside of a BASIC
    ObsoleteErrorSyntax = 304, // the Error statement, outside of a BASIC
    ObsoleteGlobalModifier = 305,
    ObsoleteLetStatement = 306,
    ObsoleteTypeHint = 307,
    ObsoleteWhileWend = 308,
    ObsoleteOnLocalErrorStatement = 309,
    RedundantByValArgument = 310, // ByVal written before an argument of a ByVal parameter: MS-VBA compiles it, MS-VBAL refuses it, it changes nothing
    EarlyBindingOpportunity = 311, // CreateObject of a class a referenced library declares: it could be New, and early-bound
    EmptyStringLiteral = 312, // "", which vbNullString says
    RedundantStepOne = 313, // Step 1, which a For loop with no Step has
    RedundantByRefModifier = 314, // ByRef written, under the convention that leaves it unwritten
    RedundantModuleOption = 315, // Option Base 0, Option Compare Binary: what a module that states no option has
    ObsoleteObjectErrorConstant = 318, // the VBA library's vbObjectError: an application error never clashes with a run-time error in RD-VBA
    PropertyAccessorOrder = 319, // the accessors of a property not written as Get, Let, Set: readability only, the order never decides which one a call reaches

    ObsoleteMemberUsage = 401, // members with an @Obsolete annotation
    InvalidAnnotation = 404, // [RD2:InvalidAnnotationInspection] an annotation written where it annotates nothing its declaration allows

    ImplementationsShouldBePrivate = 405,
    PublicDeclarationInWorksheetModule, // [RD2:PublicEnumerationDeclaredInWorksheetInspection]
    UnmatchedEventHandler = 407, // an empty event handler that does not match its event: MS-VBA and VB6 compile it, and nothing calls it
    UnderscoreInPublicClassMember = 408, // a public member of a class named with an underscore: no class can implement the class
    EncapsulatePublicField = 409, // [RD2:EncapsulatePublicFieldInspection] a Public or Global variable of a module, which any code can assign
    SuspiciousPredeclaredInstanceAccess = 410, // [RD2:SuspiciousPredeclaredInstanceAccessInspection] a class's own code naming its default instance, where Me is the object running
    ImplementedInterfaceMember = 411, // [RD2:ImplementedInterfaceMemberInspection] a class the project implements as an interface, with code in a member
    PublicControlFieldAccess = 412, // [RD2:PublicControlFieldAccessInspection] UserForm1.TextBox1.Text in another module: a control used outside its form
    MoveFieldCloserToUsage = 413, // [RD2:MoveFieldCloserToUsageInspection] a variable of the module that only one procedure refers to: it can be a local
    ModuleAnnotationHasAShortForm = 416, // '@ModuleDescription or '@IgnoreModule of a block's module: '@Description or '@Ignore above its header
    FolderAnnotationNotTheFilesFolder = 417, // '@Folder naming a folder other than the file's under the project's root, which the legacy Code Explorer shows
    IgnoreNamesNoDiagnostic = 418, // '@Ignore Nonsense: an argument that names nothing the annotation can suppress; the language server reports it
    UnrecognizedAnnotation = 419, // [RD2:UnrecognizedAnnotationInspection] an annotation no loaded extension declares: misspelled, or of one not installed
    DuplicatedAnnotation = 420, // [RD2:DuplicatedAnnotationInspection] an annotation that does not repeat, written twice for one target
    AnnotationInIncompatibleComponentType = 421, // [RD2:AnnotationInIncompatibleComponentTypeInspection] in a kind of module its declaration excludes
    MissingAnnotationArgument = 422, // [RD2:MissingAnnotationArgumentInspection] fewer arguments than the annotation's required parameters
    SuperfluousAnnotationArgument = 423, // [RD2:SuperfluousAnnotationArgumentInspection] more arguments than the annotation's parameters take
    AnnotationArgumentOfTheWrongKind = 424, // '@Folder 5: an argument that is not of the kind the annotation's parameter takes
    TextAfterAnnotation = 425, // '@Ignore RDC01001 legacy code: text that is no argument, and that no colon makes a comment; the annotation has no effect
    RenamedTextMember = 426, // Text1.Text, Text1 a TextBox of RDForms: its text is its Value
    UnportedFormUsesAddition = 427, // a member RDForms adds to VB6's Form or to one of its controls: the code does not work in VB6

    // symbol traversals [0000]
    UseMeaningfulIdentifierNames = 1001,
    HungarianNotation = 1002,

    EmptyIfBlock = 1003, // an If or ElseIf branch with no statement
    EmptyCodeBlock = 1004, // an Else, Case, Do, For, For Each or While block with no statement

    HostedDocumentCode = 1005, // a document module (.rdproj Super): the code of a host's document, which RD-VBA does not host; and a name of one in another module
    UnsupportedDocumentModule = 1006, // a document module of a host RD-VBA does not know, or a .doccls the project says nothing of
    HostLibraryNotReferenced = 1007, // a document module of a known host whose library the project does not reference
    NativeCallReachableOnEveryPlatform = 1008, // a Declare that no platform #If makes dead, and a call of one compiled where it is not declared, or everywhere
    EmptyProcedure = 1009, // a procedure with no statement
    EmptyModule = 1010, // a module that declares nothing
    VariableNotUsed = 1011, // a variable whose value nothing reads
    VariableNotAssigned = 1012, // a variable read and never assigned: it always has the default value of its type
    ParameterNotUsed = 1013, // a parameter nothing in its procedure refers to
    AssignedByValParameter = 1014, // a ByVal parameter its procedure assigns: the argument of the caller does not change
    ConstantNotUsed = 1015, // a constant of a procedure nothing refers to
    LineLabelNotUsed = 1016, // a line label nothing jumps to
    WriteOnlyProperty = 1017, // a public Property Let or Set with no Property Get
    KeywordUsedAsMemberName = 1018, // an Enum member or a member of a user-defined type named with a reserved identifier
    Win64IsABitnessTest = 1019, // #If Win64 Then: 1 on a 64-bit Mac too, as in Excel for Mac; Is64BitEnv tests the bitness
    UndefinedConditionalConstant = 1020, // #If DEV Then, DEV defined nowhere: 0, so False; a retired predefined one (Linux64) names its replacement
    UnassignedVariableUsage = 1021, // [RD2:UnassignedVariableUsageInspection] Dim n As Long: Debug.Print n: always the default value
    AssignmentNotUsed = 1022, // [RD2:AssignmentNotUsedInspection] n = 1: n = 2: the value 1 is never read
    ParameterCanBeByVal = 1023, // [RD2:ParameterCanBeByValInspection] Sub Show(n As Long) that never assigns n nor passes it on ByRef
    DefaultProjectName = 1024, // [RD2:DefaultProjectNameInspection] a project named VBAProject, reported against its .rdproj at the name
    ProcedureNotUsed = 1025, // a procedure or a property no code calls, its own calls aside
    CodeLeftOutByConditionalCompilation = 1026, // #If DEBUGMODE Then, DEBUGMODE 0: the branch's lines; the language server tells it from the dead branches
    TrustedLibraryCalledInTheExternalHost = 1027, // a Declare of a trusted library that a program run in process calls in the external host all the same
    LongPtrDependsOnBitness = 1029, // v = ObjPtr(o): a returned LongPtr given to a Long, a LongLong or a Variant: another type in the other bitness

    // execution pass diagnostics [00000]
    UnintendedConstantExpression = 11001,
    UnintendedUnconditionalStatement,
    SuspiciousValueAssignment,
    TypeCastConversion,
    BitwiseOperator = 11005, // a logical operator over numbers works on their bits
    AmbiguousConcatenation = 11006, // + of two String values, or of a String and Empty, concatenates them, which & says
    PreferErrRaiseOverErrorStatement,
    EnumerationOverArray,
    LateBoundMemberAccess,
    UnresolvedLateBoundMemberAccess = 11010, // o.Nope, o late-bound: no class o can be of has an accessible member of the name, so it raises 438
    VariantNumberStringComparison = 11011, // two Variants, a number and a String: the number is always less
    SetThroughACallFails = 11012, // Set of a call that returns no object (424), or one whose default member has no Property Set (438): MS-VBA compiles it
    VariantComparedWithStringAsText = 11013, // a Variant number compared with a String as text: MS-VBAL's table says type mismatch (13)
    CaseComparedInSelectorType = 11014, // Case Is <op> x: MS-VBA converts x to the selector's declared type; MS-VBAL states the comparison as an expression
    ValueOfObjectWithNoDefaultMember = 11015, // an object with no default member where a value is expected: MS-VBA raises 438 (91 for Nothing); MS-VBAL: compile error
    EmptyLetToArray = 11016, // Empty or Null Let-assigned to an array (a variable, a function's result): compiles, raises 13 whenever it runs
    LikePatternDeparture = 11017, // a Like pattern MS-VBA matches otherwise than MS-VBAL says: [] or [!], or an invalid element it raises 93 for only when reached
    ArgumentTypedArithmeticOverflow = 11018, // integer arithmetic of Abs/Int/Fix of a typed number: MS-VBA types the call, MS-VBAL declares Variant, which would widen
    IgnoredTypeCharacter = 11019, // Len$, CVar$: a type character on a reserved function of the library, which MS-VBAL makes invalid and MS-VBA ignores
    VariantStringThatIsNoNumberRanked = 11020, // a Variant String that is no number, compared with a number: ranked above it; MS-VBAL's table says 13
    ProcedureConstantLength = 11021, // Const K = Len(K0) in a procedure: MS-VBA compiles it there, and refuses it in a module
    ReDimOfAnImplicitVariant = 11022, // y = 5 ... ReDim y(2), y undeclared: MS-VBAL and vb6.exe re-dimension the implicit variable; MS-VBA: Invalid ReDim
    ProcedureTooLarge = 11023, // a procedure of more than 5,000 statements: MS-VBA refuses one past 64K of compiled code (Procedure too large); RD-VBA runs it
    ImplementsInDocumentModule = 11024, // Implements in a document module: MS-VBAL §5.2.4.2 forbids it in an extension module; MS-VBA compiles and runs it
    ArrayGivenASecondEmptyArgumentList = 11025, // f()(): MS-VBAL §5.6.13.1 makes it invalid; MS-VBA compiles it as the array, and raises 9 when it runs
    ObjectVariablePassedByRefIsACopy = 11026, // Bump b.Count, Count a public variable of b's class, ByRef: MS-VBAL passes the variable, MS-VBA a copy
    StringComparedWithANumberAsADouble = 11027, // "2.5" = 2: MS-VBA compares a String with a Byte, an Integer or a Long as Doubles; MS-VBAL in the number's type
    NewOfAClassNotCreatable = 11028, // New ErrObject, As New ErrObject: compiles, and creating the object always raises -2147221164 (Class not registered)
    ObjectVariablePassedLateIsACopy = 11029, // o.Twice b.Count, o an Object: MS-VBA passes a copy of b's public variable to a procedure called late
    JumpIntoForLoop = 11030, // GoTo L, L in a For body: MS-VBAL raises 92 at its Next; MS-VBA only for For Each and a Variant counter
    TrueValueIsNotMinusOne = 11031, // #If Not DEV with #Const DEV = 1: a True that is not -1, read through an operator that works on its bits (Not 1 is -2)
    ForEachControlEmptiedAfterLoop = 11032, // For Each c In r ... Next: Debug.Print c.Address - MS-VBAL keeps the last element in c; MS-VBA empties it (Nothing)
    ReservedNameAcceptedByMSVBA = 11033, // Enum E: Date: End Enum - MS-VBAL §3.3.5.2 reserves Date; MS-VBA compiles it as an Enum member
    NameRefusedByMSVBA = 11034, // Dim Long As Long - MS-VBAL §3.3.5.2 allows the name; MS-VBA refuses it (Expected: identifier)
    CollectionSetToNothingInItsOwnLoop = 11035, // Set c = Nothing in For Each v In c: RD-VBA leaves c as it is while the loop runs; MS-VBA destroys the Collection, the loop ends
    NegativeLineNumber = 11036, // -5:, GoTo -5: a line number with a minus, which MS-VBAL's grammar has no form for and MS-VBA compiles
    NonBreakingSpaceInName = 11037, // a declared name with a U+00A0, which no MS-VBAL identifier has and MS-VBA compiles
    IIfSideEffect = 11039, // [RD2:IIfSideEffectInspection] IIf(c, Compute(1), 2): a Function or Property Get in the TruePart or FalsePart runs whatever the condition
    StrOfAFraction = 11040, // Str(0.5): MS-VBA writes " .5", with no zero before the point; MS-VBAL writes the let-coercion's " 0.5"
    StrOfAnErrorValue = 11041, // Str(CVErr(5)): MS-VBA raises 13; MS-VBAL writes "Error 5"
    WriteOfAFraction = 11042, // Write #1, 0.5: MS-VBA writes .5, with no zero before the point; MS-VBAL writes the let-coercion's 0.5
    ObjectLetToVariantProperty = 11043, // c.Item = o, Property Let Item(v As Variant): MS-VBA passes the object; MS-VBAL §5.4.3.8 passes its default member's value
    LSetOfARecordWithAString = 11044, // LSet a = b, a or b a record with a variable-length String: MS-VBAL allows it; MS-VBA: Compile error: Type mismatch
    LetToADefaultMemberWithNoPropertyLet = 11045, // os = 5, os's default member a Property Get or a Function with no Property Let: MS-VBAL compiles it, MS-VBA refuses it
    LetThroughAVariantGetOrFunction = 11046, // o.Value = 5, Value a Variant Property Get with no Let (or a Variant Function): MS-VBAL 451/450, MS-VBA assigns through what it returns, or 424
    ObjectLetToObjectProperty = 11047, // h.Pic = p, Property Let Pic(v As Object): MS-VBA passes the object; MS-VBAL §5.5.1.1 makes the Let invalid, §5.5.1.2.13 424
    LateBoundFriendMemberAccess = 11048, // o.Reset, a Friend Sub, o late-bound in its own project: RD-VBA runs it, as MS-VBAL has it; MS-VBA raises 438
    SingleLineIfWithNoStatement = 11049, // If x Then: with nothing after the colon: VB6 runs it as an If with no statement; MS-VBAL §5.4.2.9 has no reading
    LetToAnObjectWithNoDefaultMember = 11050, // p = 5, h.Plain = 5, of a class with no default member: compiles, raises 438 (91 for Nothing) whenever it runs
    SetToAnIncompatibleClass = 11051, // Set s = a, a's class never s's nor implementing it (§5.5.2.2.1): compiles, raises 13 whenever it runs with an object
    ArgumentOfAnIncompatibleClass = 11052, // Draw a, Sub Draw(ByVal s As IShape), a's class never IShape nor implementing it: compiles, 13 with an object
    MemberNotOnDeclaredInterface = 11053, // [RD2:MemberNotOnInterfaceInspection] ws.Rnage, ws a Worksheet: not declared by a library's class, bound at run time
    ModuleNamedWithAReservedIdentifier = 11054, // Attribute VB_Name = "Shared": MS-VBAL §4.2 says a module's name SHOULD NOT be a reserved-identifier; the module loads and runs
    WithPlaceFreedInsideTheBlock = 11055, // With f(0): With .Dyn(1): Erase f - MS-VBA raises no error 10 and reads the freed array
    ArgumentOfAConstantOnlyParameterNotConstant = 11056, // db.Execute("SELECT ... " & id): a library runs the text as a command, and a value joined into it can change what it runs
    LateBoundInaccessibleAccessor = 11057, // o.N = 5, a Private Let beside a Public Get: MS-VBA runs it; MS-VBAL §5.3.1.1 does not allow it
    ParenthesesDoNotProtectADeclareString = 11059, // GetWindowsDirectoryA (s), 260: MS-VBA gives s what the function wrote; MS-VBAL §5.6.6 has (s) a value
    ByValStringOfADeclareIsGivenBack = 11060, // Declare Function F Lib "x" (ByVal s As String): a variable given to s takes what the function writes in it
    ByValVariantGivenToAsAny = 11061, // F ByVal v, v a Variant, Declare Sub F (a As Any): MS-VBA gives the library the Variant's type number, RD-VBA its value

    /*
     * [20000-20999]: the debugger and edit-and-continue, issued by the language server while a program waits
    */
    EditNotApplied = 20001, // an edit made while the program waits that is not applied to it: picked up when it is run again, or it does not compile

    /*
     * [30000-30999]: the builder, what rdc run and rdc build refuse a workspace with (ProgramRunner, in RDCore.Runtime.Support, writes the code)
    */
    NoEntryPoint = 30001, // no Sub Main, the entry point the .rdproj names declared nowhere, or a Library project: the program has nowhere to start
    AmbiguousEntryPoint = 30002, // more than one standard module declares the Sub Main, and the .rdproj names none

    /*
     * [31000-31999]: the workspace and its project files, issued by the language server against a project's .rdproj
    */
    CircularProjectReference = 31001, // NavalLib references NavalWindow, which references NavalLib: a project references itself, through other projects or not
    // 31002 is WorkspaceFolderRefused, reserved by the .rdworkspace's spec and not implemented
    // a .rdproj that is not JSON, or has a member that is not what the format says: no project is loaded, and each module is analyzed alone
    ProjectFileUnreadable = 31003,
    // a library a project's .rdproj references that cannot be loaded: its types are unknown to the project's code, and the finding is on the reference's text
    ProjectReferenceNotLoaded = 31004,
}

public static class RDCoreDiagnosticIds
{
    extension(RDCoreDiagnosticId id)
    {
        public RDCoreDiagnosticCode ToCode() => new(RDCoreDiagnosticCode.CorePrefix, (int)id);

        public string ToDiagnosticCode() => id.ToCode().ToString();
    }

    extension(AnalyzerFinding finding)
    {
        // the core diagnostic of the finding; null for a code that is not one.
        public RDCoreDiagnosticId? Id => finding.Code.Prefix == RDCoreDiagnosticCode.CorePrefix && Enum.IsDefined((RDCoreDiagnosticId)finding.Code.Number)
            ? (RDCoreDiagnosticId)finding.Code.Number
            : null;
    }
}
