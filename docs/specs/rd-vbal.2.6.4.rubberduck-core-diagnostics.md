# 2.6.4 Rubberduck Core Diagnostics

**Rubberduck Core diagnostics** are the analyzer findings issued by the `RDCore.Diagnostics` analyzers. They cover implicit declarations, obsolete syntax, misleading constructs, every inspection that the legacy Rubberduck add-in shipped, and further inspections beyond those.

|||
|---|---|
|Code family|`RDC`, defined by `RDCoreDiagnosticId` (in `RDCore.Diagnostics`); the enum value is the code|
|Title|per finding|
|Raised by|the `RDCore.Diagnostics` analyzers|
|Severity|spans `Hint` through `Error`, per finding|

Any other *language core diagnostics* issued from RDCore.Diagnostics are to be documented under an `RDC00000` code; see [**RD-VBAL §1.1.4** Core Diagnostics](rd-vbal.1.1.4.core-diagnostics.md).

## Published codes

An analyzer is a pure function of facts (`IModuleAnalyzer`): the environment host runs the semantic analysis pass and says what
is true of the code, and an analyzer decides what is worth saying
([**RD-VBAL §5.0.3** Semantic Analysis](rd-vbal.5.0.semantics.md)). An analyzer that is not given the fact it reads has nothing to say.

What the code *means* is a fact the host vouches for. How it is *written* - a keyword that is there or is not, where a name is - is a fact of the syntax tree, which
the analyzer is given along with the model: those analyzers read the tree, and a module that did not parse has nothing for them to say.

Not every fact is ready at the same time, and a finding that is ready is not held back for one that is not. An analyzer belongs to a **phase**
(`IModuleAnalyzer.Phase`, `AnalysisPhase`): the *static* phase has the syntax tree and the facts of the host's static pass, which are there as soon as a module is
loaded; the *runtime* phase has the facts that come of evaluating the code of the module, which take longer. The language server asks for the phases in turn and, for a
client that is pushed diagnostics, publishes each as soon as it arrives together with the ones before it (a publication replaces the one before it). A client that
pulls diagnostics is answered when every phase is. An analyzer that does not say is of the static phase.

The severity of a finding is a choice of the analyzer ([**RD-VBAL §2.6** Diagnostics](rd-vbal.2.6.diagnostics.md)): a **Hint** states a fact, an **Information**
(a *suggestion*) is a finding that a code action could fix, and a **Warning** is serious enough to break a build that treats warnings as errors.

|Code|Title|Severity|Reads|
|---|---|---|---|
|[`RDC00101`](../diagnostics/rdc00101.md)|Implicit declarations enabled|Warning|`ModuleSemanticModel.OptionExplicit`|
|[`RDC00102`](../diagnostics/rdc00102.md)|Implicit non-default array base|Hint|the syntax tree: an `Option Base 1` directive|
|[`RDC00103`](../diagnostics/rdc00103.md)|Implicit type declarations enabled|Hint|the syntax tree: a `Def<Type>` directive|
|[`RDC00104`](../diagnostics/rdc00104.md)|Implicit ByRef modifier|Information|the syntax tree: `ParameterDeclarationNode.ParameterKind`, when `DiagnosticsOptions.ByRefModifier` is `Explicit`, except in a procedure whose `DeclarationFact.Role` is `InterfaceImplementation` or `EventHandler`|
|[`RDC00105`](../diagnostics/rdc00105.md)|Implicit Public member|Information|the syntax tree: `MemberDeclarationNode.AccessModifier`|
|[`RDC00106`](../diagnostics/rdc00106.md)|Implicit Variant declaration|Information|the syntax tree: a declaration with no type, and the `Def<Type>` directives|
|[`RDC00107`](../diagnostics/rdc00107.md)|Implicit Variant return type|Information|the syntax tree: a function with no type, and the `Def<Type>` directives|
|[`RDC00112`](../diagnostics/rdc00112.md)|Implicit narrowing conversion|Warning|`ProcedureSemanticModel.Runtime`: the `ConversionFact`s the language core states about the code of the procedure|
|[`RDC00114`](../diagnostics/rdc00114.md)|Implicit array declaration|Information|`ModuleSemanticModel.Declarations`: a local whose `DeclarationFact.DeclaredBy` is `ReDim`|
|[`RDC00115`](../diagnostics/rdc00115.md)|Implicit result local|Information|the syntax tree, and `ProcedureSemanticModel.Expressions`: a name of the procedure, read in its body, bound to it and not a call of it|
|[`RDC00116`](../diagnostics/rdc00116.md)|Implicit For step|Information|the syntax tree: a `ForStatementNode` with no `StepExpression`, when `DiagnosticsOptions.ForStep` is `Explicit`|
|[`RDC00117`](../diagnostics/rdc00117.md)|Implicit constant type|Information|the syntax tree: a `ConstantDeclarationNode` with no `As` clause and no type hint|
|[`RDC00118`](../diagnostics/rdc00118.md)|Variant form of a String function|Information|`ProcedureSemanticModel.Expressions`: an `ExpressionFact` with a `StringForm`, which the library function it is bound to states (`SymbolProperties.StringForm`); for the fix, a `$` after the name|
|[`RDC00119`](../diagnostics/rdc00119.md)|Implicit default member access|Information|`ProcedureSemanticModel.Runtime`: a `ConversionFact` with `ConversionSemanticFlags.ObjectOperand`, at its operand of a class type; `ProcedureSemanticModel.Expressions`: an `ExpressionFact` that `IsLetCoerced`, of a class (`TypeKind`), not an array, which also finds the code the runtime pass does not reach; neither of a class with no `DefaultMember`, which is `RDC11015`'s; and the syntax tree's `Let` assignments whose target has a `MemberAccessOperationSemanticFlags.DefaultMember` access without `ArgumentList`, of a member the target does not name, or, where the runtime pass states no access at the target (a target that is Nothing raises 91 first, and the runtime pass has no value of a parameter, only an assumed one), the `DefaultMember` of the target's `ExpressionFact`, unless it is a function that requires no argument; for the fix, the name of that member, and for a read the operand's `DefaultMember` with no `RequiredParameters`|
|[`RDC00120`](../diagnostics/rdc00120.md)|Implicit unbound default member access|Warning|the same facts as `RDC00119`, at an operand or a `Let` target declared `Object`|
|[`RDC00121`](../diagnostics/rdc00121.md)|Indexed default member access|Information|`ProcedureSemanticModel.Runtime`: the member accesses with `MemberAccessOperationSemanticFlags.Implicit`, `DefaultMember` and `ArgumentList` (an empty list included), and neither `DictionaryAccess`, `LateBound` nor `Recursive`, read or assigned; the facts the host states at one access are read together; for the fix, the `Callee` of the syntax tree's `IndexExpressionNode` at the access|
|[`RDC00122`](../diagnostics/rdc00122.md)|Indexed unbound default member access|Warning|the same, with `LateBound`|
|[`RDC00123`](../diagnostics/rdc00123.md)|Bang notation|Information|the member accesses with `Implicit`, `DefaultMember` and `DictionaryAccess`, and neither `LateBound` nor `Recursive`; for the fix, the `Owner` and `Member` of the syntax tree's `DictionaryAccessExpressionNode` at the access|
|[`RDC00124`](../diagnostics/rdc00124.md)|Unbound bang notation|Warning|the same, with `DictionaryAccess` and `LateBound`|
|[`RDC00125`](../diagnostics/rdc00125.md)|Suspicious Let assignment|Warning|the syntax tree's `Let` assignments whose target is an object (a default member, as `RDC00119` finds it, or declared `Object`) and whose value is the operand of a `ConversionSemanticFlags.ObjectOperand` conversion, or an `ExpressionFact` of a class or `Object`, not an array, with `IsLetCoerced`, which the static pass also states of a target that is Nothing or a parameter; for the fix, the target's default member and the `DefaultMember` of the value's `ExpressionFact`, with no `RequiredParameters`; for the `Set` fix, the target's `ExpressionFact` (a variable, or a property whose `Accessors` have `Set`) and the value's `TypeKind` and `DeclaredType`|
|[`RDC00126`](../diagnostics/rdc00126.md)|Indexed recursive default member access|Information|the accesses of `RDC00121`, with `Recursive`: the default member takes no arguments, and they go to the default member of the object it returns (of the object when it is known, of its declared class when it is not); for the fix, the access's `DefaultMembers`, in the order they are called, and the `Callee` of the `IndexExpressionNode` at the access|
|[`RDC00127`](../diagnostics/rdc00127.md)|Recursive bang notation|Information|the accesses of `RDC00123`, with `Recursive`; for the fix, the access's `DefaultMembers` and the `DictionaryAccessExpressionNode` at the access|
|[`RDC00128`](../diagnostics/rdc00128.md)|Undeclared variable|Warning|`ModuleSemanticModel.Declarations`: a local whose `DeclarationFact.DeclaredBy` is `Implicit`|
|[`RDC00201`](../diagnostics/rdc00201.md)|Integer data type declaration|Information|the syntax tree: `AsTypeExpressionNode` and the `TypeHint` of a declaration node, except in the header of a procedure whose `DeclarationFact.Role` is `InterfaceImplementation` or `EventHandler`; for the fix, the `DeclarationFact.References` of the variable or the parameter (`PassedAsArguments`)|
|[`RDC00202`](../diagnostics/rdc00202.md)|Module-scope Dim declaration|Information|the syntax tree: a module-level variable with no access modifier|
|[`RDC00203`](../diagnostics/rdc00203.md)|Multiline parameter declaration|Information|the syntax tree: the range of a `ParameterDeclarationNode`|
|[`RDC00204`](../diagnostics/rdc00204.md)|Multiple declarations|Information|the syntax tree: the declarations one statement makes|
|[`RDC00205`](../diagnostics/rdc00205.md)|Misleading ByRef parameter|Information|the syntax tree: `ParameterDeclarationNode.IsByRefIgnored`|
|[`RDC00206`](../diagnostics/rdc00206.md)|Not all code paths return a value|Warning|`ProcedureSemanticModel.ReturnValue`, from the `ControlFlowGraph` of the procedure; an empty body is left out for a `Public` member of a class whose `ClassModuleSemanticFlags` are `Implemented` or `Exposed`; for the `Sub` fix, a function never assigned whose `DeclarationFactDto.ReferencedFrom` all have `DiscardsResult`, as for `RDC00217`|
|[`RDC00207`](../diagnostics/rdc00207.md)|IsMissing that is always False|Warning|the syntax tree: an `IsMissing` call of one name, bound to the library's `IsMissing` (`ExpressionFact.Binding`, `ValueExpressionSemanticFlags.BoundToLibrary`); the `ParameterDeclarationNode` of the parameter the name is bound to (`DeclarationFact.Location`): no `ParamArray`, and either not a `Variant` (`ExpressionFact.DeclaredType`) or given a default value; any other name whose `ExpressionFact.Classification` is `Constant`, or `Variable` with a `DeclaredType` that is not `Variant`|
|[`RDC00208`](../diagnostics/rdc00208.md)|Shadowed declaration|Information|`DeclarationFact.Hides`, from the resolver: what the name of a local or a parameter means as seen from the module, and what the name of a declaration of the module would mean there without it|
|[`RDC00209`](../diagnostics/rdc00209.md)|Boolean assigned in If…Else|Information|the syntax tree: an `IfBlockStatementNode` whose `Body` and `ElseBlock`, or an `InlineIfStatementNode` whose `ThenBody` and `ElseBody`, each hold one Let-assignment of a Boolean literal to the same target (`ExpressionEquivalence.AreEquivalent`)|
|[`RDC00210`](../diagnostics/rdc00210.md)|Stop statement|Information|the syntax tree: a `KeywordStatementNode` of `Stop`|
|[`RDC00211`](../diagnostics/rdc00211.md)|On Error GoTo -1|Hint|the syntax tree: an `OnErrorGoToStatementNode` whose label is the literal `-1`|
|[`RDC00212`](../diagnostics/rdc00212.md)|Unrestored On Error Resume Next|Warning|the syntax tree: an `OnErrorResumeStatementNode` that no `OnErrorGoToStatementNode` to a label or `0` follows in its procedure, in the order they are written|
|[`RDC00213`](../diagnostics/rdc00213.md)|Line continuation between keywords|Information|the trivia of the parse: `LineContinuationTriviaNode.Keyword`|
|[`RDC00214`](../diagnostics/rdc00214.md)|Procedure can be written as a function|Information|the syntax tree: a `Sub` with one `ByRef` parameter that is no `ParamArray`; the host's reference counts of that parameter: written; not a `Declare`, an implementation, a handler, or a `Public` member of a class that is `Implemented` or `Exposed` (`ClassModuleSemanticFlags`)|
|[`RDC00215`](../diagnostics/rdc00215.md)|Self-assigned declaration|Hint|the syntax tree: `AsTypeExpressionNode.AsAutoObject` of a variable declaration|
|[`RDC00216`](../diagnostics/rdc00216.md)|Function result discarded|Hint|`ExpressionFactDto.Flags`: `ResultDiscarded` without `BoundToLibrary`, on a call whose name is classified `Function`|
|[`RDC00217`](../diagnostics/rdc00217.md)|Function result always discarded|Information|`DeclarationFactDto.ReferencedFrom` of a procedure: at least one reference whose `DeclarationReference.Procedure` is another procedure, and `DeclarationReference.DiscardsResult` on every one; for the `Sub` fix, the `MemberDeclarationNode` (`NameRange`, `EndRange`, `ParameterListRange`, no `TypeHint` or `HeaderAlternatives`), its `Exit Function` `KeywordStatementNode`s, and each `AssignmentStatementNode` of the return value on lines of its own, of a `LiteralExpressionNode` or a name whose `ExpressionFact.Classification` is `Variable` (for a Let, not a class, `Object` or `Variant`)|
|[`RDC00218`](../diagnostics/rdc00218.md)|IsMissing of a Variant that is not Optional|Warning|the syntax tree: an `IsMissing` call of one name, bound to the library's `IsMissing` (`ExpressionFact.Binding`, `ValueExpressionSemanticFlags.BoundToLibrary`), whose `ExpressionFact.DeclaredType` is `Variant`: a parameter whose `ParameterDeclarationNode` (`DeclarationFact.Location`) is neither `Optional` nor a `ParamArray`, or any other name whose `ExpressionFact.Classification` is `Variable`|
|[`RDC00219`](../diagnostics/rdc00219.md)|Unreachable Case|Warning|the syntax tree: the `CaseRangeClauseNode`s of each `CaseExpressionStatementNode` of a `SelectCaseStatementNode`, against the values of the selector's `ExpressionFactDto.DeclaredType` (`Byte`, `Integer`, `Long`, `LongLong`, an `Enum`, `Boolean`); a clause value is a literal or an `ExpressionFactDto.ConstantValue` of a whole-number type that needs no conversion|
|[`RDC00220`](../diagnostics/rdc00220.md)|ParamArray ignores Option Base|Hint|the syntax tree of the file's module and of each block's module: a `ParameterDeclarationNode` that `IsParamArray`, in a module whose tree has an `Option Base 1` directive|
|[`RDC00221`](../diagnostics/rdc00221.md)|VBA.Array ignores Option Base|Hint|the file module's semantics: an `ExpressionFactDto` bound to the library's `_HiddenModule.Array` (`ValueExpressionSemanticFlags.BoundToLibrary`, `ProcedureCall`), in a module whose tree has an `Option Base 1` directive; the unqualified keyword is an `ArrayExpressionNode` and binds to no member|
|[`RDC00302`](../diagnostics/rdc00302.md)|Obsolete Call statement|Hint|`ValueExpressionSemanticFlags.ExplicitCallKeyword`|
|[`RDC00303`](../diagnostics/rdc00303.md)|Obsolete comment syntax|Information|`ModuleSemanticModel.Language` (`SupportedLanguage.UsesClassicBasicSyntax`), and the comments of the syntax tree|
|[`RDC00304`](../diagnostics/rdc00304.md)|Obsolete error syntax|Information|`ModuleSemanticModel.Language`, and the syntax tree: an `Error` statement|
|[`RDC00305`](../diagnostics/rdc00305.md)|Obsolete Global modifier|Information|the syntax tree: `AccessModifier.Global`|
|[`RDC00306`](../diagnostics/rdc00306.md)|Obsolete Let statement|Information|the syntax tree: `AssignmentKind.ExplicitLet`|
|[`RDC00307`](../diagnostics/rdc00307.md)|Obsolete type hint|Information|the syntax tree: the type hints of declarations; `ExpressionFact.Binding` of the references, bound to the project (no `ValueExpressionSemanticFlags.BoundToLibrary`), in the procedures and in the module's declarations (`ModuleSemanticModel.Expressions`)|
|[`RDC00308`](../diagnostics/rdc00308.md)|Obsolete While…Wend|Information|the syntax tree: a `WhileWendStatementNode`|
|[`RDC00309`](../diagnostics/rdc00309.md)|Obsolete On Local Error statement|Information|the syntax tree: `OnErrorGoToStatementNode.IsLocal`|
|[`RDC00310`](../diagnostics/rdc00310.md)|Redundant ByVal argument|Hint|the syntax tree: a `ByVal` argument with no compile error; its `ArgumentFact`: `Mechanism` `ExplicitByVal`, not a `ParamArray`, and a `ParameterType` other than the unknown type (`As Any`)|
|[`RDC00311`](../diagnostics/rdc00311.md)|Early binding opportunity|Information|`ExpressionFact.Creates` (`ObjectClassSource.ReferencedLibrary`)|
|[`RDC00312`](../diagnostics/rdc00312.md)|Empty string literal|Information|the syntax tree: a `LiteralExpressionNode` of a `String`, two characters long|
|[`RDC00313`](../diagnostics/rdc00313.md)|Redundant Step 1|Information|the syntax tree: a `StepExpression` that is the Integer literal `1`, when `DiagnosticsOptions.ForStep` is `Implicit`|
|[`RDC00314`](../diagnostics/rdc00314.md)|Redundant ByRef modifier|Information|the syntax tree: `ParameterKind.ExplicitByRef`, when `DiagnosticsOptions.ByRefModifier` is `Implicit`; `DeclarationFact.Role` leaves out implementations and event handlers|
|[`RDC00315`](../diagnostics/rdc00315.md)|Redundant module option|Information|the syntax tree: a `ModuleOptionDirectiveNode` of `Option Base 0` or `Option Compare Binary`|
|[`RDC00318`](../diagnostics/rdc00318.md)|Obsolete vbObjectError|Hint|the file module's semantics: an `ExpressionFactDto` bound to the library's `Constants.vbObjectError` (`ValueExpressionSemanticFlags.BoundToLibrary`), once per use; a project's own constant of that name binds to the project's|
|[`RDC00405`](../diagnostics/rdc00405.md)|Implementations should be private|Information|`DeclarationFact.Role` and `DeclarationFact.Access`; the fix, `DeclarationFact.ReferencedFrom`|
|[`RDC00407`](../diagnostics/rdc00407.md)|Unmatched event handler|Hint|`DeclarationFact.Role` (`DeclarationRole.UnmatchedEventHandler`) and `DeclarationFact.References`|
|[`RDC00408`](../diagnostics/rdc00408.md)|Underscore in a public class member|Warning|`ModuleSemanticModel.Declarations` of a class module: a public procedure, property or variable of the module named with `_`, whose `DeclarationFact.Role` is `None`, and that the syntax tree declares|
|[`RDC00409`](../diagnostics/rdc00409.md)|Public field|Information|the syntax tree: a module-level variable declared `Public` or `Global`; `ModuleSemanticsDto.Class` (whether the module is a class module, which the message says)|
|[`RDC00410`](../diagnostics/rdc00410.md)|Default instance in its own class|Warning|`ModuleSemanticsDto.Class` (`ClassModuleSemanticFlags.DefaultInstance`), and `ExpressionFactDto.Binding`: a name bound to the default instance variable the global scope declares for the class|
|[`RDC00411`](../diagnostics/rdc00411.md)|Code in a class implemented as an interface|Warning|`ModuleSemanticsDto.Class` (`ClassModuleSemanticFlags.Implemented`, which the host sets for a class that the `Implements` directive of a module of the project names), and the syntax tree: the first procedure of the class with code (a statement, or a `Dim`, `Static` or `Const`)|
|[`RDC00412`](../diagnostics/rdc00412.md)|Control used outside its form|Information|`ExpressionFactDto.Flags`: `BoundToDesignerControl`, on an expression of a module other than the control's form|
|[`RDC00413`](../diagnostics/rdc00413.md)|Module variable used in one procedure|Information|`DeclarationFactDto.ReferencedFrom` of a variable of the module (stated for a `Private` or `Dim` one, and a `Public` one of a program or of an `Option Private Module` module): every `DeclarationReference.Procedure` the same, and of the class itself for a `Public` variable of a class; the syntax tree for `WithEvents`|
|[`RDC00416`](../diagnostics/rdc00416.md)|Module annotation has a short form|Information|the parse: an `AnnotationTriviaNode` named `ModuleDescription` or `IgnoreModule` among the module annotations of a block's module ([`Annotations.GetModuleAnnotations`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Annotations.html) of its `RDCoreDocument.ParseOf`); renamed when it is a header annotation (`GetHeaderAnnotations`)|
|[`RDC00417`](../diagnostics/rdc00417.md)|Folder annotation not the file's folder|Information|the trivia of the parse: an `AnnotationTriviaNode` named `Folder` whose first argument is a string literal; the document's path, under the project root of `ModuleSemanticsDto.Module` (`SymbolUri.ProjectRootOf`)|
|[`RDC00418`](../diagnostics/rdc00418.md)|Ignore annotation names no diagnostic|Warning|the language server, in the static phase: an argument of an `AnnotationTriviaNode` named `Ignore` or `IgnoreModule` that is not a code (`RDCoreDiagnosticCode.TryParse`) or a legacy inspection name the language server maps (see [Suppression](#suppression)), or that names only language errors|
|[`RDC01001`](../diagnostics/rdc01001.md)|Use meaningful identifier names|Information|the names the syntax tree declares, `DeclarationFact.Role` and `Binding` (a lifecycle handler, and the handlers and implementations bound to a type library's or a compiled library's event or interface by `BoundLibrary` and `IsBoundInSourceProject`, are left out; a form's control's handlers, by `IsSourceAControl`, are judged), and the allow-list in `DiagnosticsOptions.MeaningfulNames`; every finding carries a `SettingFix` that adds its name to that list|
|[`RDC01002`](../diagnostics/rdc01002.md)|Hungarian notation|Information|the names the syntax tree declares, `DeclarationFact.Role` and `Binding`, left out as for `RDC01001`, and the allow-list in `DiagnosticsOptions.HungarianNotation`; every finding carries a `SettingFix` that adds its name to that list|
|[`RDC01003`](../diagnostics/rdc01003.md)|Empty If block|Information|the syntax tree: the `Body` of an `IfBlockStatementNode` or an `ElseIfBlockStatementNode`, the `ThenBody` of an `InlineIfStatementNode`, with no `StatementNode`, except where RDC11049 is raised|
|[`RDC01004`](../diagnostics/rdc01004.md)|Empty code block|Information|the syntax tree: the block of an `ElseBlockStatementNode`, a `CaseExpressionStatementNode`, a `Do` loop, a `ForStatementNode`, a `ForEachStatementNode` or a `WhileWendStatementNode`, with no `StatementNode`|
|[`RDC01005`](../diagnostics/rdc01005.md)|Hosted document code|Error|the host's `DocumentModuleFact` of a document module whose code presumes its host, with the bindings of its expressions and its procedures named as the host's event handlers; and the module's `DocumentModules`, with each use of one of those names that refers to nothing or to the variable it implicitly declares, which it reports in place of _Variable not defined_|
|[`RDC01006`](../diagnostics/rdc01006.md)|Unsupported document module|Error|the host's `DocumentModuleFact`, which names no host class; or a `.doccls` document that has none|
|[`RDC01007`](../diagnostics/rdc01007.md)|Host library not referenced|Error|the host's `DocumentModuleFact`, whose host class the project's references do not have|
|[`RDC01008`](../diagnostics/rdc01008.md)|Native call reachable on every platform|Warning|`DeclarationFact.StatementsCompiledOn` of a `Declare`, and `ExpressionFact.NativeCall` (`DeclaredByStatement`) of a call of one: the platforms of each statement and of the call, which the host found by evaluating the module's `#If` blocks for each platform; the syntax tree's `ExternalMemberDeclarationNode`, for the fix|
|[`RDC01009`](../diagnostics/rdc01009.md)|Empty procedure|Information|the syntax tree: a procedure with no `StatementNode`; `ModuleSemanticModel.Class` and `Document`, and in a class module `MemberDeclarationNode.AccessModifier` and `DeclarationFact.Role` (a `Public` member with no role, of a class that is `Implemented` or `Exposed`, may be a member of an interface)|
|[`RDC01010`](../diagnostics/rdc01010.md)|Empty module|Information|the syntax tree: no declaration, `Implements` or statement; `ModuleSemanticModel.Document`, and `ModuleParseResult.Designer` or a designer's `Begin` in the module header|
|[`RDC01011`](../diagnostics/rdc01011.md)|Variable not used|Information|the host's reference counts of a variable (`DeclarationFactDto.References`, stated for a local, a `Private` variable, and a `Public` one of a program or of an `Option Private Module` module): no read, no argument; not a `WithEvents` variable, not a loop's control variable|
|[`RDC01012`](../diagnostics/rdc01012.md)|Variable not assigned|Warning|the host's reference counts of a variable, as for `RDC01011`: read, never written, and passed to no call that may assign it (a procedure of the module, and one of a standard module of the project once every module has a model, is followed: an assignment it makes counts as a write at once, and a call that only reads the variable counts once every procedure of each module the chain goes through was analyzed completely); not a dynamic array (a fixed-size one is judged: an element write counts as a write), a variable a `ReDim` target is bound to (by name when it is bound to nothing), a `WithEvents` variable, a variable declared `As New`, a user-defined type or a type that does not resolve (by `DeclarationFactDto.TypeKind`: a class, `Object` and an `Enum` are judged)|
|[`RDC01013`](../diagnostics/rdc01013.md)|Parameter not used|Information|the host's reference counts of a parameter: none; not of a `Declare`, an `Event`, an implementation, a handler, or a `Public` member of a class that is `Implemented` or `Exposed` (`ClassModuleSemanticFlags`). A parameter of an interface member or of an `Event` is reported when `DeclarationFactDto.IsReferredToByABoundMember` is `false`: the project has implementations or handlers, and none refers to its own parameter at that position|
|[`RDC01014`](../diagnostics/rdc01014.md)|Assigned ByVal parameter|Information|the host's reference counts of a `ByVal` parameter (or the value parameter of a `Property Let`/`Set`): written|
|[`RDC01015`](../diagnostics/rdc01015.md)|Constant not used|Information|the host's reference counts of a constant: no read, no argument; a `Public` constant has a count in a program and in an `Option Private Module` module only|
|[`RDC01016`](../diagnostics/rdc01016.md)|Line label not used|Information|the syntax tree: a `LineLabelNode` that no `GoTo`, `GoSub`, `On ... GoTo`, `On ... GoSub`, `Resume` or `On Error GoTo` of its procedure names; line numbers are not reported|
|[`RDC01017`](../diagnostics/rdc01017.md)|Write-only property|Information|the syntax tree: a `Public`, `Global` or implicitly public `Property Let`/`Set` with no `Property Get` of its name; once per name|
|[`RDC01018`](../diagnostics/rdc01018.md)|Keyword used as a member name|Information|the names the syntax tree declares: an Enum member or a member of a user-defined type that `VBIdentifier.IsReserved`, in brackets or not; a name `RDC11033` or `RDC11034` reports is left to them|
|[`RDC01019`](../diagnostics/rdc01019.md)|Win64 is a bitness test|Hint|the precompiler trivia: each `Win64` a `#If`, `#ElseIf` or `#Const` reads (`ConditionalConstantReads`); not when the module or the project declares `Win64`, nor with `Environment.Win64OnlySetOnWindows` (`ModuleSemanticsDto`)|
|[`RDC01020`](../diagnostics/rdc01020.md)|Undefined conditional constant|Hint|`ModuleSemanticModel.UndefinedConditionalConstants`: the names the host found no constant for, the project's and the command line's considered|
|[`RDC01021`](../diagnostics/rdc01021.md)|Unassigned variable usage|Warning|`ProcedureSemanticModel.InitialValueReads` with `IsOnlyValue`: reads that only the initial value of an automatic local reaches; not an array, a user-defined type, an `As New` variable, nor in a `Len`/`LenB` argument|
|[`RDC01022`](../diagnostics/rdc01022.md)|Assignment not used|Information|`ProcedureSemanticModel.UnreadAssignments`: of a local non-array variable or a parameter (the flow keeps a `ByRef` parameter live to the end); not `Set x = Nothing`|
|[`RDC01023`](../diagnostics/rdc01023.md)|Parameter can be passed by value|Information|the host's reference counts of a `ByRef` parameter: no write, no argument; not an array, a `ParamArray`, a user-defined type, nor a parameter whose signature is another's; an interface member's or an event's parameter when `DeclarationFact.IsWrittenByABoundMember` is `false`|
|[`RDC01024`](../diagnostics/rdc01024.md)|Default project name|Information|a project analyzer (`IProjectAnalyzer`), run for each project over `rdcore/diagnostics/project`: `ProjectAnalysisContext.Project.Name`, reported on the `.rdproj` at `ProjectAnalysisContext.NameRange`|
|[`RDC01025`](../diagnostics/rdc01025.md)|Procedure not used|Information|the host's reference counts of a procedure or a property with no `Role` (`DeclarationFactDto.ReferencedFrom`, stated as for `RDC01011`): every reference is in its own code (`DeclarationReference.Procedure`); the fix, the lines of each `MemberDeclarationNode` of the name (`LineEdits.WholeLinesOf`)|
|[`RDC01026`](../diagnostics/rdc01026.md)|Code left out by conditional compilation|Hint, tagged `Unnecessary`|the language server, in the static phase: each branch the host evaluated as dead (`DefineSymbolsResult.DeadBranches`) when it last defined the module's symbols from the document as it reads now, from the first line after its directive to the end of its last line|
|[`RDC11005`](../diagnostics/rdc11005.md)|Bitwise operator|Hint|`ProcedureSemanticModel.Runtime`: `LogicalOperatorSemanticFlags.IsBitwiseSemantics` of the `LogicalOperatorFact`s|
|[`RDC11006`](../diagnostics/rdc11006.md)|Ambiguous concatenation|Information|`ProcedureSemanticModel.Runtime`: `ArithmeticOperatorSemanticFlags.VBStringEffectiveType` of the `ArithmeticOperatorFact`s of `+`|
|[`RDC11010`](../diagnostics/rdc11010.md)|Unresolved late-bound member access|Warning|`ProcedureSemanticModel.Runtime`: a `MemberAccessFact` with `MemberAccessOperationSemanticFlags.LateBound`, an empty `LateBoundCandidates` and no `Error`; once per access|
|[`RDC11011`](../diagnostics/rdc11011.md)|Variant number compared with a Variant String|Warning|`ProcedureSemanticModel.Runtime`: `ComparisonOperatorSemanticFlags.IsVariantStringNumericException` of the `ComparisonOperatorFact`s|
|[`RDC11012`](../diagnostics/rdc11012.md)|Set of a call that always fails|Error|the syntax tree's `Set` statements: a target that calls a function, or a property with a `Property Get` and no `Property Set` (`ExpressionFact.Accessors`), outside its own body, whose `TypeKind` is `Class`, not an array, of a class whose default member has no `Property Set` (`ExpressionFact.DefaultMember`); on a line where `ProcedureSemanticModel.Runtime` does not already report the error 438|
|[`RDC11013`](../diagnostics/rdc11013.md)|Variant compared with a String as text|Warning|`ProcedureSemanticModel.Runtime`: `ComparisonOperatorSemanticFlags.IsVariantComparedWithStringAsText` of the `ComparisonOperatorFact`s|
|[`RDC11014`](../diagnostics/rdc11014.md)|Case Is compared in the selector's type|Warning|`ProcedureSemanticModel.Runtime`: `CaseClauseSemanticFlags.ComparisonForm` of the `CaseClauseStatementFact`s, where `ComparedIn` is not `SpecifiedEffectiveType`|
|[`RDC11015`](../diagnostics/rdc11015.md)|Object with no default member used as a value|Warning|the `ExpressionFact`s that are `IsLetCoerced`, whose `TypeKind` is `Class`, not an array, with no `DefaultMember`; for the `Set` fix, the `Let` the fact is the value of, whose target's `ExpressionFact` is a variable of `TypeKind` `Variant`|
|[`RDC11016`](../diagnostics/rdc11016.md)|Empty or Null assigned to an array|Warning|the syntax tree's `Let` assignments to a target whose `ExpressionFact.IsArray`, and the `ArgumentFact`s of a parameter declared an array, not a `ParamArray`, not `IsExternal`: a value whose `ExpressionFact.DeclaredType` is `Empty` or `Null`|
|[`RDC11017`](../diagnostics/rdc11017.md)|Like pattern MS-VBA matches otherwise than specified|Warning|`ProcedureSemanticModel.Runtime`: `ComparisonOperatorSemanticFlags.LikePatternHasEmptyCharList` and `LikePatternIsInvalid` of the `ComparisonOperatorFact`s|
|[`RDC11018`](../diagnostics/rdc11018.md)|Integer arithmetic of Abs, Int or Fix that can overflow|Warning|the syntax tree: a `+`, `-` or `*` whose `ExpressionFact.DeclaredType` is `Byte`, `Integer` or `Long`, an operand of which is a call of one argument bound to the library's `Abs`, `Int` or `Fix` (`ValueExpressionSemanticFlags.BoundToLibrary`), and the argument is declared a number|
|[`RDC11019`](../diagnostics/rdc11019.md)|Type character ignored on a function of the library|Warning|the syntax tree: a reserved name written with a type character, bound to what a library declares under the name without it (`ValueExpressionSemanticFlags.BoundToLibrary`), whose `ExpressionFact.DeclaredType` is not the character's type|
|[`RDC11020`](../diagnostics/rdc11020.md)|Variant String that is no number, compared with a number|Warning|`ProcedureSemanticModel.Runtime`: `ComparisonOperatorSemanticFlags.IsVariantStringThatIsNoValueRanked` of the `ComparisonOperatorFact`s|
|[`RDC11021`](../diagnostics/rdc11021.md)|Constant of a procedure valued with Len|Warning|the syntax tree: a `Const` of a procedure whose value calls `Len`|
|[`RDC11022`](../diagnostics/rdc11022.md)|ReDim of a variable declared implicitly|Warning|the syntax tree's `ReDim` statements, and `ModuleSemanticModel.Declarations`: a local whose `DeclarationFact.DeclaredBy` is `Implicit`, used before the `ReDim`|
|[`RDC11023`](../diagnostics/rdc11023.md)|Procedure MS-VBA refuses as too large|Warning|the syntax tree: the statements of a procedure|
|[`RDC11024`](../diagnostics/rdc11024.md)|Implements in a document module|Warning|the host's `DocumentModuleFact`, and the module's `Implements` directives|
|[`RDC11025`](../diagnostics/rdc11025.md)|Array given a second empty argument list|Warning|the syntax tree: an empty argument list given to an expression that has one, whose `ExpressionFact.DeclaredType` is an array|
|[`RDC11026`](../diagnostics/rdc11026.md)|Public variable of an object passed ByRef as a copy|Warning|its `ArgumentFact`: `Mechanism` by reference or a `ParamArray`, not `IsLibrary`; the syntax tree: a member access whose owner (or `With` target) has the `TypeKind` `Class`, classified as a variable, or an element of one whose `TypeKind` is `Variant`|
|[`RDC11027`](../diagnostics/rdc11027.md)|String compared with a number as a Double|Warning|`ProcedureSemanticModel.Runtime`: the `ComparisonOperatorFact`s of `Double` effective type whose `StringOperand` has another `SpecifiedEffectiveType`, where its two Let-coerced values, or the errors they raise, can answer otherwise|
|[`RDC11028`](../diagnostics/rdc11028.md)|New of a class that is never created|Warning|`ModuleSemanticModel.Classes`: a `ClassFact` that is not `IsRegistered`; the syntax tree's `New` expressions, by the `Binding` of their `ExpressionFact`s; `ModuleSemanticModel.Declarations`: `DeclarationFact.AutoInstantiates`|
|[`RDC11029`](../diagnostics/rdc11029.md)|Public variable of an object passed late as a copy|Hint|the syntax tree: a call of a member whose owner (or `With` target) has the `TypeKind` `Object` or `Variant`; each argument judged as for `RDC11026`|
|[`RDC11030`](../diagnostics/rdc11030.md)|Jump into a For loop|Warning|`ProcedureSemanticModel.JumpsIntoLoops`: the `JumpIntoLoopFact`s `JumpIntoLoopAnalysis` finds in the procedure's lowered body|
|[`RDC11031`](../diagnostics/rdc11031.md)|True value that is not -1|Warning|the syntax tree's conditions, with the `ConstantValue` and the declared type of each operand's `ExpressionFact` (`TruthValueOperations`); the syntax tree's precompiler trivia for `#If`, `#ElseIf` and `#Const`, with the module's own `#Const` values, the project's constants as the host states them (`ModuleSemanticsDto`), and the predefined constants, `1` or `0` (`PredefinedConditionalConstants`)|
|[`RDC11032`](../diagnostics/rdc11032.md)|For Each variable read after the loop ran out|Warning|`ProcedureSemanticModel.EmptiedControlReads`: the `EmptiedControlReadFact`s `ForEachControlAnalysis` finds on the `ControlFlowGraph`|
|[`RDC11033`](../diagnostics/rdc11033.md)|Reserved name that MS-VBA accepts|Warning|the names the syntax tree declares: an Enum member named `Date`, `DoEvents` or `CDec`, not in brackets|
|[`RDC11034`](../diagnostics/rdc11034.md)|Name that MS-VBA refuses|Warning|the names the syntax tree declares outside brackets: `Local`, or a reserved type identifier other than `Date` and `String`, except as a member of a user-defined type; `Me` as a member of one; `Name` as an Enum member|
|[`RDC11035`](../diagnostics/rdc11035.md)|Collection set to Nothing inside its own For Each loop|Warning|the syntax tree: a `Set` to `Nothing` of the variable a `For Each` walks, inside the loop, whose target has an `ExpressionFact`|
|[`RDC11036`](../diagnostics/rdc11036.md)|Negative line number|Warning|the syntax tree: a `LineNumberNode` below 0, or a jump whose label is a negated literal (`On Error GoTo -1` aside)|
|[`RDC11037`](../diagnostics/rdc11037.md)|Non-breaking space in a name|Warning|the syntax tree: the name of a declaration or a line label, or the module's `VB_Name` attribute value, with a U+00A0|
|[`RDC11039`](../diagnostics/rdc11039.md)|Function called whatever the IIf condition|Warning|the syntax tree (the `TruePart` and `FalsePart` arguments of a call bound to `Interaction.IIf`) and `ExpressionFactDto`: a `ProcedureCall` of a `Function` or `Property Get`, bound to anything but a VBA library function that changes nothing and raises no error; or an `UnboundMember` member access (`.` or `!`)|
|[`RDC11040`](../diagnostics/rdc11040.md)|Str of a number between -1 and 1|Warning|`ProcedureSemanticModel.Expressions`: a call whose callee is bound to `Conversion.Str` or `Conversion.Str$`, with the declared type of its argument (`Single`, `Double`, `Currency`, `Decimal`, `Variant`), or the value of a literal|
|[`RDC11041`](../diagnostics/rdc11041.md)|Str of an Error value|Warning|`ProcedureSemanticModel.Expressions`: a call whose callee is bound to `Conversion.Str` or `Conversion.Str$`, given a call bound to `Conversion.CVErr`|
|[`RDC11042`](../diagnostics/rdc11042.md)|Write # of a number between -1 and 1|Warning|The syntax tree's `PrintStatementNode`s of `Write`, with the declared type of each item (`Single`, `Double`, `Currency`, `Decimal`, `Variant`) in `ProcedureSemanticModel.Expressions`, or the value of a literal|
|[`RDC11043`](../diagnostics/rdc11043.md)|Object assigned with Let to a Variant property|Warning|the syntax tree's `Let` assignments and `ExpressionFactDto`: the property the target names, bound outside the procedure the `Let` is in, with a `LetValueTypeKind` of `Variant`; and the value's: a `TypeKind` of `Class` or `Object`, not an array; for the fixes, the value's `DefaultMember` and the property's `Accessors`|
|[`RDC11044`](../diagnostics/rdc11044.md)|LSet of a record that holds a variable-length String|Warning|`ProcedureSemanticModel.Runtime`: `FixedAssignmentSemanticFlags.SourceHoldsVariableLengthString` or `DestinationHoldsVariableLengthString` of a `UserDefinedTypeCopy`|
|[`RDC11045`](../diagnostics/rdc11045.md)|Let through a default member with no Property Let|Warning|the syntax tree's `Let` assignments to a name, a member access or `Me` with no argument list, and the target's `ExpressionFact`: `TypeKind` `Class`, not an array, a `DefaultMember` that is a function or a `Property Get` with no `Property Let` and no required parameter, and a target that is not a property with a `Property Let` of its own (`Accessors`)|
|[`RDC11046`](../diagnostics/rdc11046.md)|Let through a Variant property or function|Warning|the syntax tree's `Let` assignments, and the `ExpressionFact` of the target's callee: a function, or a property with a `Property Get` and no `Property Let` (`Accessors`), declared `Variant`, and bound to a member other than the procedure the `Let` is in|
|[`RDC11047`](../diagnostics/rdc11047.md)|Object assigned with Let to an object property|Warning|the syntax tree's `Let` assignments and `ExpressionFactDto`: the property the target names, bound outside the procedure the `Let` is in, with a `LetValueTypeKind` of `Class` or `Object`; and the value's: a `TypeKind` of `Class` or `Object`, not an array|
|[`RDC11049`](../diagnostics/rdc11049.md)|Single-line If with no statement|Warning|the syntax tree: an `InlineIfStatementNode` with no `ElseBody`, whose `ThenBody` holds nothing|
|[`RDC11050`](../diagnostics/rdc11050.md)|Let to an object with no default member|Warning|the syntax tree's `Let` assignments to a name, a member access, `Me` or an index expression, and the target's `ExpressionFact`: `TypeKind` `Class`, not an array, no `DefaultMember`, no `Property Let` of its own (`Accessors`), and bound to a member other than the procedure the `Let` is in; for the `Set` fix, the target a variable or a property whose `Accessors` have `Set`, and the value `Nothing` or an `ExpressionFact` of the target's `DeclaredType`|
|[`RDC11051`](../diagnostics/rdc11051.md)|Set to an incompatible class|Warning|the value of an assignment, and its `ExpressionFactDto`: a [`SetCoercion`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.SetCoercionFact.html) whose `Relation` is `Unrelated`, which the host states between two classes of the workspace's projects from their `Implements` statements|
|[`RDC11052`](../diagnostics/rdc11052.md)|Argument of an incompatible class|Warning|an expression other than an assignment's value, and its `ExpressionFactDto`: a `SetCoercion` whose `Relation` is `Unrelated`, which the host states for an argument Set-assigned to a parameter declared as a class|
|[`RDC11053`](../diagnostics/rdc11053.md)|Member not on the declared interface|Warning|`ProcedureSemanticModel.Runtime`: a `MemberAccessFact` with `MemberAccessOperationSemanticFlags.LateBound` and `NotOnDeclaredInterface`, no `Error`, and `LateBoundCandidates` not empty; the class named is the `DeclaredType` of the object's `ExpressionFact`, or of the `With` block's; once per access|
|[`RDC11054`](../diagnostics/rdc11054.md)|Module named with a reserved identifier|Warning|the module's own name (its `VB_Name`, or its file's when it has none), when `VBIdentifier.IsReservedIdentifier` is true of it; **MS-VBAL §4.2**|
|[`RDC20001`](../diagnostics/rdc20001.md)|Edit not applied to the waiting program|Information|the language server, while a program waits: the host's `rdcore/host/debug/editStatus`|
|[`RDC30001`](../diagnostics/rdc30001.md)|No entry point|Error|`rdc run` and `rdc build`, on standard error: `ProgramEntryPoint.Of` resolves none (`NotFound`, `Library`)|
|[`RDC30002`](../diagnostics/rdc30002.md)|More than one entry point|Error|`rdc run` and `rdc build`, on standard error: `ProgramEntryPoint.Of` resolves several (`Ambiguous`, its `Candidates` named)|
|[`RDC31001`](../diagnostics/rdc31001.md)|Circular reference of projects|Error|the language server, on each `.rdproj` on the cycle, as the workspace loads and reloads: [`ProjectReferenceCycles.Find`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Workspace.ProjectReferenceCycles.html) over the workspace's projects|

What the host's static pass found wrong with the code is not an opinion: it is reported as the `VBC` compile error it is, by the same
extension, from the same model. Likewise, a run-time error that evaluating the code finds an instruction raises *whenever it runs* (`RuntimeFacts.Errors`) is reported
in the runtime phase as the `VBR` error it is, where the instruction is, with the severity of an error: `n = 5678` into a `Byte` is
[`VBR00006`](../diagnostics/vbr00006.md) before the program runs. An error the code raises for itself (`Error`, `Err.Raise`) is a fact an analyzer may read, and is not
reported; see [**RD-VBAL §2.6.3** Runtime Errors](rd-vbal.2.6.3.runtime-errors.md).

### Runtime facts

What an analyzer of the runtime phase reads is `ProcedureSemanticModel.Runtime` ([`RuntimeFacts`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Facts.RuntimeFacts.html)), which travels
as [`RuntimeFactsDto`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Platform.Protocol.RuntimeFactsDto.html). Every fact is stated by the runtime semantics themselves, as they evaluate each
instruction of the procedure once (the *sweep*), and only when it is true of the code however the procedure is called:

|Facts|What they say|Flags|
|---|---|---|
|`Conversions` ([`ConversionFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Facts.ConversionFact.html))|every let-coercion the code asks for, its site and operand|`ConversionSemanticFlags`|
|`Operations` ([`OperatorFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Facts.OperatorFact.html))|every operation of an operator, with its effective type; a comparison says how `String` values compare (`Option Compare`)|`ArithmeticOperatorSemanticFlags`, `ConcatOperationSemanticFlags`, `ComparisonOperatorSemanticFlags`, `LogicalOperatorSemanticFlags`|
|`Operations` ([`MemberAccessFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Facts.MemberAccessFact.html))|every member the code accesses: named (`a.b`, `.b`), a dictionary access (`a!b`), the default member of an indexed object, the enumeration member a `For Each` uses, and the member an assignment writes|`MemberAccessOperationSemanticFlags`|
|`Statements` ([`StatementFact`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Semantics.Facts.StatementFact.html))|what an `LSet`, `RSet` or `With` statement is|`FixedAssignmentSemanticFlags`, `WithStatementSemanticFlags`|
|`Errors`|every run-time error an instruction raises whenever it runs|-|

An error is stated only when nothing the instruction did was *assumed*: the value of a variable or a parameter, what a procedure that is not called returns, the
state of the standard library or of the outside world (files, `Rnd`, `CreateObject`), or what another instruction left behind (a loop's counter, a `With` block's
target). `Dim c As Collection: c.Add 1` raises error 91 when it runs, but the sweep does not follow paths and cannot tell that nothing set `c`, so it says nothing.
The bounds of a fixed-size array are not assumed: they are its declaration's, whatever it holds. `Dim a(5) As Long: a(6) = 1` is error 9 whenever it runs, and
is stated; what an element holds is assumed, so `x = 1 \ a(1)` says nothing.

A late-bound member access (`MemberAccessOperationSemanticFlags.LateBound`) states its `LateBoundCandidates`: each member of its name of a class its object may
be of, with its access modifier, as the code of the access sees it (a `Friend` member is its own project's). The classes are those of the objects the module's
`Set` statements give the variable, when nothing else can assign it: a local, or a `Private` variable of the module, that no `For Each` or call by reference
assigns. An empty list means the access raises error 438. The candidates are not known for a parameter, a public variable, a variable that is never given an
object, an object of a class that another class implements, or an extensible class that does not declare the member.

A member that an extensible class does not declare is late-bound too, on a variable declared as the class
([**MS-VBAL §5.6.12** Member Access Expressions](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/af3a4059-3059-4e79-8aa5-685324fb266a)).
For a class of the VBA library (`c.Nope` of a `Collection`) the list is empty: the platform implements the class, and its objects have no members it does
not declare. For a class of another library, or a class module with `Attribute VB_Extensible = True`, the candidates are not known.

`MemberAccessOperationSemanticFlags.CallByNameAccess` is not stated yet: a `CallByName` call is a call of the library, which the sweep does not look into.

An access of a default member that the code does not name, given an argument list or the name of a dictionary access, states the default members it goes
through in the order they are called (`MemberAccessFact.DefaultMembers`), from the class the object is declared as
([**RD-VBAL §5.6.13** Index Expressions](rd-vbal.5.6.13.index-expressions.md)). When `Child` is the default member of `t`'s class and `Item` that of the
class `Child` returns, `t(1)` goes through `Child` and `Item`, and is `t.Child().Item(1)` written out. None is stated when an `Object`, a `Variant` or a
class that is not known is on the way, when the arguments index an array a member returns, or when a default member returns a class the chain already
went through.

A hidden default member of a library's class can stand for other members, which the library's file states and its type library cannot: Excel's
`Range._Default` is `Item` given arguments (`r(1)` is `r.Item(1)`) and `Value` given none (`x = r` is `x = r.Value`). Its fact carries them
(`DefaultMemberFact.WrittenAs`), on an expression of the class (`ExpressionFact.DefaultMember`) and in the default members an access goes through, so a code
fix writes the members the code can name. `rdc export-library` keeps them, as it keeps the members that are design-time only, from the file it replaces.

### Suppression

Settings configure diagnostics: they disable a code for the user or the workspace (`Analysis.DisabledDiagnostics`), and the analyzer that finds it skips
that work. The `'@Ignore` and `'@IgnoreModule` annotations of legacy Rubberduck are deprecated, and kept as a suppression in the source of the codes they
list. Every provider still analyzes the document, and the language server drops the suppressed findings from what it publishes, whichever provider found
them.

|Written|Suppresses the findings of|
|---|---|
|`'@Ignore` or `'@IgnoreModule`, in a file of one module|the whole file, wherever the annotation is written|
|`'@IgnoreModule`, in a file that has blocks|the module it is in: a block's module, its header's comment lines included, or the file's own module outside every block (`RDCoreDocument.ParseOf`)|
|`'@Ignore` on the comment lines directly above a block's header|that block's module ([`Annotations.GetHeaderAnnotations`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Annotations.html))|
|`'@Ignore` anywhere else in a file that has blocks|none|

- **Arguments:** codes and legacy inspection names, separated by commas: `'@Ignore RDC00315, ProcedureNotUsed`. A code of any provider is written as
  the code. A legacy name, written without its `Inspection` suffix, stands for the core codes that took its place (`LegacyInspectionNames`).
- **No argument:** every code that can be disabled.
- **Language errors:** a `VBC`, `VBR` or `VBA` finding is never suppressed (`RDCoreDiagnosticCode.CanBeDisabled`).
- **An argument that suppresses nothing** is reported as [`RDC00418`](../diagnostics/rdc00418.md), at the argument.

## Language Core Conditions and Analyzer Opinions

The `VBC`, `VBR` and `VBA` diagnostic families describe conditions the language core defines. `RDC` diagnostics are opinions of the analyzer.

Shadowing of `VBA` library definitions should be detected in the semantic layer and reported through semantic flags, so that RDCore.Diagnostics can issue shadowed declaration diagnostics; see [**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md) and [**RD-VBAL §1.1.3** Core Semantic Flags](rd-vbal.1.1.3.core-semantic-flags.md).

## Extension Diagnostics

**Extension point:** diagnostics contributed by other extensions must use their own prefix, distinct from `RDC`, so that codes stay unique and traceable to their source. The `RDX00000` format and third-party prefixes are specified in [**RD-VBAL §1.1.4** Core Diagnostics](rd-vbal.1.1.4.core-diagnostics.md).
