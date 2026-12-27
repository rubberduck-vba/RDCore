/*
* Copyright (C) 2014 Ulrich Wolffgang <u.wol@wwu.de>
*
* This program is free software: you can redistribute it and/or modify
* it under the terms of the GNU General Public License as published by
* the Free Software Foundation, either version 3 of the License, or
* (at your option) any later version.
* 
* This program is distributed in the hope that it will be useful,
* but WITHOUT ANY WARRANTY; without even the implied warranty of
* MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
* GNU General Public License for more details.
* 
* You should have received a copy of the GNU General Public License
* along with this program. If not, see <http://www.gnu.org/licenses/>.
*/

/* VBA grammar based on MS VBAL */

parser grammar VBAParser;

options {
    tokenVocab = VBALexer;
    superClass = VBABaseParser;
    contextSuperClass = VBABaseParserRuleContext;
 }

startRule : module EOF;

module :
    endOfStatement?
    moduleAttributes
    moduleHeader?
    moduleAttributes
    moduleConfigReferences?
    moduleConfig?
    moduleAttributes
    moduleDeclarations
    moduleAttributes
    moduleBody
    moduleAttributes
    // A module can consist of WS as well as line continuations only.
    whiteSpace?
;

moduleHeader : VERSION whiteSpace numberLiteral whiteSpace? CLASS? endOfStatement;

moduleConfigReferences: moduleConfigReferenceElement+;

moduleConfigReferenceElement: 
    OBJECT whiteSpace? EQ whiteSpace? STRINGLITERAL whiteSpace? SEMICOLON whiteSpace? STRINGLITERAL endOfStatement
;

moduleConfig :
    BEGIN (whiteSpace (GUIDLITERAL | expression) whiteSpace unrestrictedIdentifier whiteSpace?)? endOfStatement
        (moduleConfig | moduleConfigProperty | moduleConfigElement)+
    END endOfStatement
;

moduleConfigProperty :
    BEGINPROPERTY whiteSpace unrestrictedIdentifier (LPAREN numberLiteral RPAREN)? (whiteSpace GUIDLITERAL)? endOfStatement
        (moduleConfigProperty | moduleConfigElement)*
    ENDPROPERTY endOfStatement
;

moduleConfigElement :
    (unrestrictedIdentifier | lExpression) whiteSpace? EQ whiteSpace? (shortcut | resource | expression | germanStyleFloatingPointNumber) endOfStatement
;

germanStyleFloatingPointNumber : 
    INTEGERLITERAL COMMA INTEGERLITERAL
    | COMMA INTEGERLITERAL
;

shortcut :
	(POW singleLetter)
	| ((PERCENT | PLUS? POW?) L_BRACE IDENTIFIER R_BRACE)
;

resource :
	DOLLAR? expression COLON (numberLiteral | BARE_HEX_LITERAL | unrestrictedIdentifier)
;

moduleAttributes : (attributeStmt endOfStatement)*;
attributeStmt : ATTRIBUTE whiteSpace attributeName whiteSpace? EQ whiteSpace? attributeValue (whiteSpace? COMMA whiteSpace? attributeValue)*;
attributeName : lExpression;
attributeValue : expression;

moduleDeclarations : (moduleDeclarationsElement endOfStatement)*;

moduleOption : 
    OPTION_BASE whiteSpace numberLiteral                       # optionBaseStmt
    | OPTION_COMPARE whiteSpace (BINARY | TEXT | DATABASE)     # optionCompareStmt
    | OPTION_EXPLICIT                                          # optionExplicitStmt
    | OPTION_PRIVATE_MODULE                                    # optionPrivateModuleStmt
;

moduleDeclarationsElement :
    whiteSpace? 
    ( attributeStmt
    | declareStmt
    | defDirective
    | enumerationStmt 
    | eventStmt
    | moduleConstStmt
    | implementsStmt
    | moduleVariableStmt
    | moduleOption
    | udtDeclaration)
;

moduleVariableStmt :
	variableStmt
	(endOfLine attributeStmt)*
;

moduleConstStmt :
	constStmt
	(endOfLine attributeStmt)*
;

moduleBody : 
    whiteSpace?
    ((moduleBodyElement | attributeStmt) endOfStatement)*;

moduleBodyElement : 
    (commentOrAnnotation)*
    functionStmt 
    | propertyGetStmt 
    | propertySetStmt 
    | propertyLetStmt 
    | subStmt 
;

// a label may be the last thing of a block, right before the line that ends it (`Fin: End If`): it is matched here, in the block, because a label the
// block's end matched instead would be a decision ANTLR makes after leaving this rule, where the predicates of a label are not weighed the same way, and
// `Fin:` was found no viable alternative. The rules that end a block still allow the label too; the block takes it first.
block : (blockStmt endOfStatement)* (statementLabelDefinition whiteSpace?)?;

// a procedure's header is no statement: it ends the procedure before it, which is missing its end (see IsProcedureHeaderAhead).
blockStmt :
    statementLabelDefinition whiteSpace? mainBlockStmt?
    | {!IsProcedureHeaderAhead()}? mainBlockStmt;

mainBlockStmt :
    fileStmt
    | attributeStmt
    | constStmt
    | doLoopStmt
    | endStmt
    | eraseStmt
    | errorStmt
    | exitStmt
    | forEachStmt
    | forNextStmt
    | goSubStmt
    | goToStmt
    | ifStmt
    | singleLineIfStmt
    | implementsStmt
    | midStatement
    | letStmt
    | lsetStmt
    | onErrorStmt
    | onGoToStmt
    | onGoSubStmt
    | raiseEventStmt
    | redimStmt
    | resumeStmt
    | returnStmt
    | rsetStmt
    | selectCaseStmt
    | setStmt
    | stopStmt
    | variableStmt
    | whileWendStmt
    | withStmt
    | circleSpecialForm
    | scaleSpecialForm
    | pSetSpecialForm
    // last of the four: its leading expression is any expression, so `Form1.Scale (0, 0)-(1, 1)` is one too, and an ambiguity is resolved in favor of the
    // alternative listed first.
    | lineSpecialForm
    | unqualifiedObjectPrintStmt
    | callStmt
    | nameStmt
    ;
    catch[RecognitionException re] { if (!RecoverToStatementBoundary(re)) throw; }

// 5.4.5 File Statements
fileStmt :
    openStmt
    | closeStmt
    | seekStmt
    | lockStmt
    | unlockStmt
    | lineInputStmt
    | widthStmt
    | printStmt
    | writeStmt
    | inputStmt
    | putStmt
    | getStmt
;


// 5.4.5.1 Open Statement
openStmt : OPEN whiteSpace pathName (whiteSpace modeClause)? (whiteSpace accessClause)? (whiteSpace lock)? whiteSpace AS whiteSpace fileNumber (whiteSpace lenClause)?;
pathName : expression;
modeClause : FOR whiteSpace fileMode;
fileMode : APPEND | BINARY | INPUT | OUTPUT | RANDOM;
accessClause : ACCESS whiteSpace access;
access :
    READ
    | WRITE
    | READ_WRITE
;
lock :
    SHARED
    | LOCK_READ
    | LOCK_WRITE
    | LOCK_READ_WRITE
;
lenClause : LEN whiteSpace? EQ whiteSpace? recLength;
recLength : expression;


// 5.4.5.1.1 File Numbers
fileNumber : markedFileNumber | unmarkedFileNumber;
markedFileNumber : HASH expression;
unmarkedFileNumber : expression;


// 5.4.5.2 Close Statement
// Reset is not a statement here: it is a Sub of the library (VBA.FileSystem.Reset), called by its name, which a procedure of the project hides.
closeStmt : CLOSE (whiteSpace fileNumberList)?;
fileNumberList : fileNumber (whiteSpace? COMMA whiteSpace? fileNumber)*;


// 5.4.5.3 Seek Statement
seekStmt : SEEK whiteSpace fileNumber whiteSpace? COMMA whiteSpace? position;
position : expression;


// 5.4.5.4 Lock Statement
lockStmt : LOCK whiteSpace fileNumber (whiteSpace? COMMA whiteSpace? recordRange)?;
recordRange :
    startRecordNumber
    | (startRecordNumber whiteSpace)? TO whiteSpace endRecordNumber
;
startRecordNumber : expression;
endRecordNumber : expression;


// 5.4.5.5 Unlock Statement
unlockStmt : UNLOCK whiteSpace fileNumber (whiteSpace? COMMA whiteSpace? recordRange)?;


// 5.4.5.6 Line Input Statement
lineInputStmt : LINE_INPUT whiteSpace markedFileNumber whiteSpace? COMMA whiteSpace? variableName;
variableName : expression;


// 5.4.5.7 Width Statement
widthStmt : WIDTH whiteSpace markedFileNumber whiteSpace? COMMA whiteSpace? lineWidth;
lineWidth : expression;


// 5.4.5.8   Print Statement
//The unqualifiedObjectPrintStmt is an invocation of the Print member of the enclosing form or report, which also takes an output list as argument.
printMethod : PRINT;
printStmt : printMethod whiteSpace markedFileNumber whiteSpace? COMMA (whiteSpace? outputList)?;
unqualifiedObjectPrintStmt : printMethod (whiteSpace outputList)?;

// 5.4.5.8.1 Output Lists
// MS-VBAL lets an output item follow another with nothing between them (output-list = *output-item); RD-VBA requires a space, a `;` or a `,` between two
// output clauses (RD-VBAL 5.4.5.8.1), as the VBE writes them: it writes `1(2)` as `1; (2)`. A segment is what the list holds between two spaces, in which a
// clause is never right after another. With an item allowed right after an expression, the `(` that follows a name could begin either the name's argument
// list or an item, and SLL read to the end of a nested call to tell them apart, once for each call it is nested in. A clause written right after another is
// OutputItemsNotSeparated (ModuleParser.ReportOutputItemsNotSeparated).
// An item is a value and a position a separator: MS-VBAL's output-item, a clause and a position together, is either of them, or both one after the other.
outputList : outputSegment (whiteSpace outputSegment)*;
outputSegment :
    outputPosition* outputItem (outputPosition+ outputItem)* outputPosition*
    | outputPosition+
;
outputItem : outputClause;
outputPosition : charPosition;
outputClause : spcClause | tabClause | {!IsSpcOrTabClauseAhead()}? outputExpression;
charPosition : SEMICOLON | COMMA;
outputExpression : expression;
spcClause : SPC whiteSpace? LPAREN whiteSpace? spcNumber whiteSpace? RPAREN;
spcNumber : expression; 
tabClause : TAB (whiteSpace? tabNumberClause)?;
tabNumberClause : LPAREN whiteSpace? tabNumber whiteSpace? RPAREN;
tabNumber : expression;


// 5.4.5.9 Write Statement
writeStmt : WRITE whiteSpace markedFileNumber whiteSpace? COMMA (whiteSpace? outputList)?;


// 5.4.5.10 Input Statement
inputStmt : INPUT whiteSpace markedFileNumber whiteSpace? COMMA whiteSpace? inputList;
inputList : inputVariable (whiteSpace? COMMA whiteSpace? inputVariable)*;  
inputVariable : expression;


// 5.4.5.11   Put Statement
putStmt : PUT whiteSpace fileNumber whiteSpace? COMMA whiteSpace? recordNumber? whiteSpace? COMMA whiteSpace? data;
recordNumber : expression;
data : expression;


// 5.4.5.12 Get Statement
getStmt : GET whiteSpace fileNumber whiteSpace? COMMA whiteSpace? recordNumber? whiteSpace? COMMA whiteSpace? variable; 
variable : expression;


constStmt : (variableVisibility whiteSpace)? CONST whiteSpace constSubStmt (whiteSpace? COMMA whiteSpace? constSubStmt)*;
constSubStmt : identifier (whiteSpace asTypeClause)? whiteSpace? EQ whiteSpace? expression;

declareStmt : (visibility whiteSpace)? DECLARE whiteSpace (PTRSAFE whiteSpace)? (FUNCTION | SUB) whiteSpace identifier whiteSpace (CDECL whiteSpace)? LIB whiteSpace STRINGLITERAL (whiteSpace ALIAS whiteSpace STRINGLITERAL)? (whiteSpace? argList)? (whiteSpace asTypeClause)? (endOfLine attributeStmt)*;

argList : LPAREN (whiteSpace? arg (whiteSpace? COMMA whiteSpace? arg)*)? whiteSpace? RPAREN;

// MS-VBAL 5.3.1.5: a parameter's name is a name (IDENTIFIER, TYPED-NAME), as a variable's is, and no reserved identifier: `ByVal Mod As Long` names nothing.
// The rule reads a reserved identifier there all the same, and the parse reports it as a syntax error at the name (ModuleParser.ReportReservedParameterNames):
// read as no name, it leaves the words before it (ByVal) to be read as the name, and the procedure's header ends there.
arg : (OPTIONAL whiteSpace)? ((BYVAL | BYREF) whiteSpace)? (PARAMARRAY whiteSpace)? unrestrictedIdentifier (whiteSpace? LPAREN whiteSpace? RPAREN)? (whiteSpace? asTypeClause)? (whiteSpace? argDefaultValue)?;

argDefaultValue : EQ whiteSpace? expression;

// 5.2.2 Implicit Definition Directives
defDirective : defType whiteSpace letterSpec (whiteSpace? COMMA whiteSpace? letterSpec)*;
defType :
    DEFBOOL | DEFBYTE | DEFINT | DEFLNG | DEFLNGLNG | DEFLNGPTR | DEFCUR |
    DEFSNG | DEFDBL | DEFDATE | 
    DEFSTR | DEFOBJ | DEFVAR
;
// universalLetterRange must appear before letterRange because they both match the same amount in the case of A-Z but we prefer the universalLetterRange.
// singleLetter must appear at the end to prevent premature bailout
letterSpec : universalLetterRange | letterRange | singleLetter;

singleLetter : {MatchesRegex(TextOf(TokenAtRelativePosition(1)),"^[a-zA-Z]$")}? IDENTIFIER;

// We make a separate universalLetterRange rule because it is treated specially in VBA. This makes it easy for users of the parser
// to identify this case. Quoting MS VBAL:
// "A <universal-letter-range> defines a single implicit declared type for every <IDENTIFIER> within 
// a module, even those with a first character that would otherwise fall outside this range if it was 
// interpreted as a <letter-range> from A-Z.""
universalLetterRange : {EqualsString(TextOf(TokenAtRelativePosition(1)),"A") && EqualsString(TextOf(TokenAtRelativePosition(3)),"Z")}? IDENTIFIER MINUS IDENTIFIER;
 
letterRange : singleLetter MINUS singleLetter;


// a Do with no condition and a Do with its condition after Loop are one alternative: as two, they would be told apart only past the body, after Loop, and a
// syntax error in the body would leave the parse no alternative to read the Do with.
doLoopStmt :
    DO endOfStatement
    block
    statementLabelDefinition? whiteSpace? LOOP (whiteSpace (WHILE | UNTIL) whiteSpace expression)?
    |
    DO whiteSpace (WHILE | UNTIL) whiteSpace expression endOfStatement
    block
    statementLabelDefinition? whiteSpace? LOOP
;

enumerationStmt: 
    (visibility whiteSpace)? ENUM whiteSpace identifier endOfStatement 
    enumerationStmt_Constant* 
    END_ENUM
;

enumerationStmt_Constant : identifier (whiteSpace? EQ whiteSpace? expression)? endOfStatement;

// We add "END" as a statement so that it does not get resolved to some nonsensical property.
endStmt : END;

eraseStmt : ERASE whiteSpace expression (whiteSpace? COMMA whiteSpace? expression)*;

errorStmt : ERROR whiteSpace expression;

eventStmt : (visibility whiteSpace)? EVENT whiteSpace identifier whiteSpace? argList;

exitStmt : EXIT_DO | EXIT_FOR | EXIT_FUNCTION | EXIT_PROPERTY | EXIT_SUB;

forEachStmt : 
    FOR whiteSpace EACH whiteSpace expression whiteSpace IN whiteSpace expression
	// non-greedy, as forNextStmt's: see there.
	(endOfStatement blockStmt)*?
    (endOfStatement statementLabelDefinition? whiteSpace? NEXT (whiteSpace expression)?
	| whiteSpace? COMMA whiteSpace? expression)
;

// expression EQ expression refactored to expression to allow SLL
forNextStmt : 
    FOR whiteSpace expression whiteSpace TO whiteSpace expression stepStmt? whiteSpace*
	// the statements of the loop end as soon as the line that ends it can: a label right before Next (`Fin: Next`) is decided at the end of the line
	// before it, where the predicate that makes `Fin:` a label and not a call (IsLabelAhead) is not weighed, and a greedy loop took it for a statement.
	(endOfStatement blockStmt)*?
    (endOfStatement statementLabelDefinition? whiteSpace? NEXT (whiteSpace expression)? 
	| whiteSpace? COMMA whiteSpace? expression)
; 

stepStmt : whiteSpace STEP whiteSpace expression;

functionStmt :
    (visibility whiteSpace)? (STATIC whiteSpace)? FUNCTION whiteSpace? functionName (whiteSpace? argList)? (whiteSpace? asTypeClause)? endOfStatement
    block
    statementLabelDefinition? whiteSpace? END_FUNCTION
    (endOfLine attributeStmt)*
    ;
    catch[RecognitionException re] { if (!RecoverToProcedureBoundary(re)) throw; }
functionName : identifier;

goSubStmt : GOSUB whiteSpace expression;

goToStmt : GOTO whiteSpace expression;

// 5.4.2.8 If Statement
// the line ends right after Then (MS-VBAL's EOL, which a ':' is not): `If x Then:` is a single-line If, and an End If after it closes no block.
ifStmt :
    IF whiteSpace booleanExpression whiteSpace THEN endOfIfHeader
    block
    (statementLabelDefinition? whiteSpace? elseIfBlock)*
    (statementLabelDefinition? whiteSpace? elseBlock?)
    statementLabelDefinition? whiteSpace? END_IF
;
// the end of the line after Then, and the blank lines and separators before the first statement of the block. A rule of its own, which can end after the
// line: a token no statement begins with is the block's to read past (StatementBoundErrorStrategy.Sync), and not an error of the If's.
endOfIfHeader : endOfLine whiteSpace? endOfStatement?;
elseIfBlock :
    ELSEIF whiteSpace booleanExpression whiteSpace THEN endOfStatement block
    | ELSEIF whiteSpace booleanExpression whiteSpace THEN whiteSpace? block
;
elseBlock :
    ELSE endOfStatement block
;

// 5.4.2.9 Single-line If Statement
singleLineIfStmt : ifWithNonEmptyThen | ifWithEmptyThen;
ifWithNonEmptyThen : IF whiteSpace? booleanExpression whiteSpace? THEN whiteSpace? listOrLabel (whiteSpace singleLineElseClause)?;
// `If x Then:` with nothing after its colons and no Else is a single-line If with no statement, as VB6 and MS-VBA read it (RD-VBAL §5.4.2.9).
ifWithEmptyThen : IF whiteSpace? booleanExpression whiteSpace? THEN whiteSpace? (emptyThenStatement? singleLineElseClause | emptyThenStatement);
singleLineElseClause : ELSE whiteSpace? listOrLabel?;

// lineNumberLabel should actually be "statement-label" according to MS VBAL but they only allow lineNumberLabels:
// A <statement-label> that occurs as the first element of a <list-or-label> element has the effect 
// as if the <statement-label> was replaced with a <goto-statement> containing the same 
// <statement-label>. This <goto-statement> takes the place of <line-number-label> in 
// <statement-list>.  
listOrLabel :
    lineNumberLabel (whiteSpace? COLON whiteSpace? sameLineStatement?)*
    | (COLON whiteSpace?)? sameLineStatement (whiteSpace? COLON whiteSpace? sameLineStatement?)*
;

sameLineStatement : mainBlockStmt;
emptyThenStatement : (COLON whiteSpace?)+;
booleanExpression : expression;

implementsStmt : IMPLEMENTS whiteSpace expression;

// 5.4.3.8 Let Statement
// The target is an l-expression (MS-VBAL 5.6), which has no output list, but the lExpression rule has one (objectPrintExpr). Without the predicate,
// `Debug.Print x = 0` would be a Let of 0 to `Debug.Print x`, letStmt being listed before callStmt, instead of the Print of x = 0. With `Let`, it is a Let.
// Likewise `Debug.Assert (x) = 0` is the call of Assert with the one argument `(x) = 0`, and no Let: Debug has no member that is assigned to.
letStmt :
    LET whiteSpace lExpression whiteSpace? EQ whiteSpace? expression
    | {!IsObjectPrintWithOutputList() && !IsDebugAssertCallAhead()}? lExpression whiteSpace? EQ whiteSpace? expression
;

lsetStmt : LSET whiteSpace expression whiteSpace? EQ whiteSpace? expression;

onErrorStmt : (ON_ERROR | ON_LOCAL_ERROR) whiteSpace (GOTO whiteSpace expression | RESUME whiteSpace NEXT);

onGoToStmt : ON whiteSpace expression whiteSpace GOTO whiteSpace expression (whiteSpace? COMMA whiteSpace? expression)*;

onGoSubStmt : ON whiteSpace expression whiteSpace GOSUB whiteSpace expression (whiteSpace? COMMA whiteSpace? expression)*;

propertyGetStmt :
    (visibility whiteSpace)? (STATIC whiteSpace)? PROPERTY_GET whiteSpace functionName (whiteSpace? argList)? (whiteSpace asTypeClause)? endOfStatement
    block
    statementLabelDefinition? whiteSpace? END_PROPERTY
    (endOfLine attributeStmt)*
    ;
    catch[RecognitionException re] { if (!RecoverToProcedureBoundary(re)) throw; }

propertySetStmt :
    (visibility whiteSpace)? (STATIC whiteSpace)? PROPERTY_SET whiteSpace subroutineName (whiteSpace? argList)? endOfStatement
    block
    statementLabelDefinition? whiteSpace? END_PROPERTY
    (endOfLine attributeStmt)*
    ;
    catch[RecognitionException re] { if (!RecoverToProcedureBoundary(re)) throw; }

propertyLetStmt :
    (visibility whiteSpace)? (STATIC whiteSpace)? PROPERTY_LET whiteSpace subroutineName (whiteSpace? argList)? endOfStatement
    block
    statementLabelDefinition? whiteSpace? END_PROPERTY
    (endOfLine attributeStmt)*
    ;
    catch[RecognitionException re] { if (!RecoverToProcedureBoundary(re)) throw; }

// 5.4.2.20 RaiseEvent Statement
raiseEventStmt : RAISEEVENT whiteSpace identifier (whiteSpace? LPAREN whiteSpace? eventArgumentList? whiteSpace? RPAREN)?;
eventArgumentList : eventArgument (whiteSpace? COMMA whiteSpace? eventArgument)*;
eventArgument : (BYVAL whiteSpace)? expression;

// 5.4.3.3 ReDim Statement
// To make the grammar non-ambiguous we treat redim statements as index expressions.
// For this to work the argumentList rule had to be changed to support "lower bound arguments", e.g. "1 To 10".
redimStmt : REDIM whiteSpace (PRESERVE whiteSpace)? redimDeclarationList;
redimDeclarationList : redimVariableDeclaration (whiteSpace? COMMA whiteSpace? redimVariableDeclaration)*;
redimVariableDeclaration : expression (whiteSpace asTypeClause)?;

// 5.4.3.5 Mid/MidB/Mid$/MidB$ Statement
// This needs to be explicitly defined to distinguish between Mid as a function and Mid as a keyword.
midStatement : modeSpecifier whiteSpace?
    LPAREN whiteSpace?
    lExpression whiteSpace? COMMA whiteSpace? expression whiteSpace? (COMMA whiteSpace? expression whiteSpace?)? 
    RPAREN 
    whiteSpace? EQ whiteSpace? 
    expression;
modeSpecifier :	(MID | MIDB) DOLLAR? ;

integerExpression : expression;

// a name and a colon at the start of a line are a label, never a call: see IsLabelAhead. Blanks begin the argument list only before an argument: see
// IsArgumentListAhead.
// `Debug.Assert(x) = 0`, with no blank before the parenthesis and more of the statement after its closing one, is the call of Assert with the argument
// `(x) = 0` (MS-VBA reads it as `Debug.Assert (x) = 0`): lExpression would take `Debug.Assert(x)` as the callee, so the callee is written out.
// See IsDebugAssertArgumentAhead.
callStmt :
    CALL whiteSpace lExpression
    | {IsDebugAssertArgumentAhead()}? debugAssertTarget argumentList
    | {!IsLabelAhead()}? lExpression ({IsArgumentListAhead()}? whiteSpace argumentList)?
;
debugAssertTarget : debugObject whiteSpace? DOT whiteSpace? debugAssertMember;
debugObject : DEBUG;
debugAssertMember : identifier;

resumeStmt : RESUME (whiteSpace (NEXT | expression))?;

returnStmt : RETURN;

rsetStmt : RSET whiteSpace expression whiteSpace? EQ whiteSpace? expression;

// 5.4.2.11 Stop Statement
stopStmt : STOP;

nameStmt : NAME whiteSpace expression whiteSpace AS whiteSpace expression;

// 5.4.2.10 Select Case Statement
selectCaseStmt :
    SELECT whiteSpace? CASE whiteSpace? selectExpression endOfStatement
    (statementLabelDefinition? whiteSpace? caseClause)*
    statementLabelDefinition? whiteSpace? caseElseClause?
    statementLabelDefinition? whiteSpace? END_SELECT
;
selectExpression : expression;
caseClause :
    CASE whiteSpace rangeClause (whiteSpace? COMMA whiteSpace? rangeClause)* endOfStatement block
;
caseElseClause : CASE whiteSpace? ELSE endOfStatement block;
rangeClause :
    (IS whiteSpace?)? comparisonOperator whiteSpace? expression
    | selectStartValue whiteSpace TO whiteSpace selectEndValue 
    | expression
;
selectStartValue : expression;
selectEndValue : expression;

setStmt : SET whiteSpace lExpression whiteSpace? EQ whiteSpace? expression;

subStmt :
    (visibility whiteSpace)? (STATIC whiteSpace)? SUB whiteSpace? subroutineName (whiteSpace? argList)? endOfStatement
    block
    statementLabelDefinition? whiteSpace? END_SUB
    (endOfLine attributeStmt)*
    ;
    catch[RecognitionException re] { if (!RecoverToProcedureBoundary(re)) throw; }
subroutineName : identifier;

// 5.2.3.3 User Defined Type Declarations
// member list includes trailing endOfStatement
udtDeclaration : (visibility whiteSpace)? TYPE whiteSpace untypedIdentifier endOfStatement udtMemberList END_TYPE;  
udtMemberList : (udtMember endOfStatement)+; 
udtMember : reservedNameMemberDeclaration | untypedNameMemberDeclaration;
untypedNameMemberDeclaration : untypedIdentifier whiteSpace? optionalArrayClause;
reservedNameMemberDeclaration : unrestrictedIdentifier whiteSpace asTypeClause;
optionalArrayClause : (arrayDim whiteSpace)? asTypeClause;

// 5.2.3.1.3 Array Dimensions and Bounds
arrayDim : LPAREN whiteSpace? boundsList? whiteSpace? RPAREN;
boundsList : dimSpec (whiteSpace? COMMA whiteSpace? dimSpec)*;
dimSpec : (lowerBound whiteSpace?)? upperBound;
lowerBound : constantExpression whiteSpace? TO;
upperBound : constantExpression;

constantExpression : expression;

variableStmt : (DIM | STATIC | variableVisibility) whiteSpace variableListStmt;
variableListStmt : variableSubStmt (whiteSpace? COMMA whiteSpace? variableSubStmt)*;
variableSubStmt : (WITHEVENTS whiteSpace)? identifier (whiteSpace? arrayDim)? (whiteSpace asTypeClause)?;

whileWendStmt : 
    WHILE whiteSpace expression endOfStatement 
    block
    statementLabelDefinition? whiteSpace? WEND
;

withStmt :
    WITH whiteSpace expression endOfStatement 
    block 
    statementLabelDefinition? whiteSpace? END_WITH
;

// Special forms with special syntax, only available in VBA reports or VB6 forms and pictureboxes.
// lineSpecialFormOption is required if expression is missing
// the object and the word together are one l-expression (`Line`, `Form1.Line`, `.Line`), entered as a callee: VBABaseParser leaves the blanks before an
// argument list out of it, so `Line (0, 0) - (1, 1)` begins with its first point, and not with an index of Line.
lineSpecialForm : lExpression whiteSpace ((STEP whiteSpace?)? tuple)?
    whiteSpace? MINUS whiteSpace?
	(STEP whiteSpace?)? tuple whiteSpace?
	(COMMA whiteSpace? expression? whiteSpace?)?
	(COMMA whiteSpace? lineSpecialFormOption)?
;
// the object is optional before the dot as well as with it: `.Circle` is the Circle of the object of the enclosing With block.
circleSpecialForm : ((expression whiteSpace?)? DOT whiteSpace?)? CIRCLE whiteSpace (STEP whiteSpace?)? tuple whiteSpace? COMMA whiteSpace? expression (whiteSpace? COMMA whiteSpace? expression?)*;
// Scale with no corners sets the scale back to twips: the corners are written both or neither. Without them, `Form1.Scale` is a call of a member named Scale
// as well, and the alternative listed first, this one, is what it is read as.
scaleSpecialForm : ((expression whiteSpace?)? DOT whiteSpace?)? SCALE (whiteSpace tuple whiteSpace? MINUS whiteSpace? tuple)?;
pSetSpecialForm : ((expression whiteSpace?)? DOT whiteSpace?)? PSET (whiteSpace STEP)? whiteSpace? tuple whiteSpace? (COMMA whiteSpace? expression)?;
tuple : LPAREN whiteSpace? expression whiteSpace? COMMA whiteSpace? expression whiteSpace? RPAREN;
lineSpecialFormOption : {EqualsStringIgnoringCase(TextOf(TokenAtRelativePosition(1)),"b","bf")}? unrestrictedIdentifier;

unrestrictedIdentifier : identifier | statementKeyword | markerKeyword | operatorIdentifier | otherReservedIdentifier;
// MS-VBAL 3.3.5.2: the reserved identifiers no other rule reads where a name is written: the marker keyword Each, the literal identifier Empty, the statement
// keyword EndIf, and the future-reserved CDecl. Read as a name where a reserved identifier can be one (a member, `x.Empty`), and as no name elsewhere: a
// parameter named with one is a syntax error at the name, and the procedure is read whole.
otherReservedIdentifier : EACH | EMPTY | END_IF | CDECL;
// MS-VBAL 3.3.5.2: an operator-identifier is a reserved-identifier, which is no name: it names a member (`x.And`, `d!Mod`), as any keyword does, and
// nothing else. `Debug.Print 1 Mod` is the operator with no right operand, and not two items, the second a variable named Mod.
operatorIdentifier : ADDRESSOF | AND | EQV | IMP | IS | LIKE | MOD | NEW | NOT | OR | TYPEOF | XOR;
legalLabelIdentifier : { !IsTokenType(TokenTypeAtRelativePosition(1),DOEVENTS,END,CLOSE,ELSE,LOOP,NEXT,RANDOMIZE,REM,RESUME,RETURN,STOP,WEND)}? identifier | markerKeyword;
//The predicate in the following rule has been introduced to lessen the problem that VBA uses the same characters used as type hints in other syntactical constructs, 
//e.g. in the bang notation (see withDictionaryAccessExpr). Generally, it is not legal to have an identifier or opening bracket follow immediately after a type hint.
//The first part of the predicate tries to exclude these two situations. Unfortunately, predicates have to be at the start of a rule. So, an assumption about the number 
//of tokens in the identifier is made. All untypedIdentifers not a foreignNames consist of exactly one token and a typedIdentifier is an untyped one followed by a typeHint,
//again a single token. So, in the majority of situations, the third token is the token following the potential type hint. 
//For foreignNames, no assumption can be made because they consist of a pair of brackets containing arbitrarily many tokens. 
//That is why the second part of the predicate looks at the first character in order to determine whether the identifier is a foreignName.
//A keyword is a legal name too (Name, Date, Open...), and is not an IDENTIFIER token: so a bang that is immediately followed by anything that begins a name is the bang
//notation and no type hint, whatever kind of token the name is (`d!Name`, not `d!` followed by `Name`).
identifier : {(!IsTokenType(TokenTypeAtRelativePosition(3),IDENTIFIER,L_SQUARE_BRACKET) && !(IsTokenType(TokenTypeAtRelativePosition(2),EXCLAMATIONPOINT) && IsNameStart(TokenAtRelativePosition(3)))) || IsTokenType(TokenTypeAtRelativePosition(1),L_SQUARE_BRACKET)}? typedIdentifier
             | untypedIdentifier;
untypedIdentifier : identifierValue;
typedIdentifier : untypedIdentifier typeHint;
identifierValue : IDENTIFIER | keyword | foreignName;
foreignName : L_SQUARE_BRACKET foreignIdentifier* R_SQUARE_BRACKET;
foreignIdentifier : ~(L_SQUARE_BRACKET | R_SQUARE_BRACKET) | foreignName;

asTypeClause : AS whiteSpace? (NEW whiteSpace)? type (whiteSpace? fieldLength)?;

baseType : BOOLEAN | BYTE | CURRENCY | DATE | DOUBLE | INTEGER | LONG | LONGLONG | LONGPTR | SINGLE | STRING | VARIANT | ANY;

comparisonOperator : LT | LEQ | GT | GEQ | EQ | NEQ | IS | LIKE;

complexType :
    // Literal Expression has to come before lExpression, otherwise it'll be classified as simple name expression instead.
    literalExpression                                                                               # ctLiteralExpr
    | lExpression                                                                                   # ctLExpr
    | builtInType                                                                                   # ctBuiltInTypeExpr
    | LPAREN whiteSpace? complexType whiteSpace? RPAREN                                             # ctParenthesizedExpr
    | TYPEOF whiteSpace complexType                                                                 # ctTypeofexpr        // To make the grammar SLL, the type-of-is-expression is actually the child of an IS relational op.
    | NEW whiteSpace complexType                                                                    # ctNewExpr
    | HASH expression                                                                               # ctMarkedFileNumberExpr // Added to support special forms such as Input(file1, #file1)
;

fieldLength : MULT whiteSpace? (numberLiteral | identifierValue);

//Statement labels can only appear at the start of a line.
statementLabelDefinition : {IsAtLineStart()}? (combinedLabels | identifierStatementLabel | standaloneLineNumberLabel);
identifierStatementLabel : legalLabelIdentifier whiteSpace? COLON;
standaloneLineNumberLabel : 
    lineNumberLabel whiteSpace? COLON
    | lineNumberLabel;
combinedLabels : lineNumberLabel whiteSpace identifierStatementLabel;
// Technically, the negative numbers are illegal but VBE can prettify a
// &HFFFFFFFF into a -1 which becomes a legal line number. Editing the same
// line subsequently then breaks it. 
lineNumberLabel : MINUS? numberLiteral; 

numberLiteral : HEXLITERAL | OCTLITERAL | FLOATLITERAL | INTEGERLITERAL;

type : (baseType | complexType) (whiteSpace? LPAREN whiteSpace? RPAREN)?;

typeHint : PERCENT | AMPERSAND | POW | EXCLAMATIONPOINT | HASH | AT | DOLLAR;

visibility : PRIVATE | PUBLIC | FRIEND | GLOBAL;

// MS-VBAL §5.2.3.1, §5.2.3.2: a variable or a constant is declared Public, Global or Private, never Friend.
variableVisibility : PRIVATE | PUBLIC | GLOBAL;

// 5.6 Expressions
expression :
    // Literal Expression has to come before lExpression, otherwise it'll be classified as simple name expression instead.
    //The same holds for Built-in Type Expression.
    whiteSpace? LPAREN whiteSpace? expression whiteSpace? RPAREN                                    # parenthesizedExpr
    | TYPEOF whiteSpace expression                                                                  # typeofexpr // To make the grammar SLL, the type-of-is-expression is actually the child of an IS relational op.
    | HASH expression                                                                               # markedFileNumberExpr // Added to support special forms such as Input(file1, #file1)
    | NEW whiteSpace expression                                                                     # newExpr
    | PLUS whiteSpace? expression                                                                   # unaryPlusOp // no operator, and the module's trivia: it binds tightest, so the tree is the one of the code the VBE keeps without it
    | expression whiteSpace? POW whiteSpace? expression                                             # powOp
    | MINUS whiteSpace? expression                                                                  # unaryMinusOp
    | expression whiteSpace? (MULT | DIV) whiteSpace? expression                                    # multOp
    | expression whiteSpace? INTDIV whiteSpace? expression                                          # intDivOp
    | expression whiteSpace? MOD whiteSpace? expression                                             # modOp
    | expression whiteSpace? (PLUS | MINUS) whiteSpace? expression                                  # addOp
    | expression whiteSpace? AMPERSAND whiteSpace? expression                                       # concatOp
    | expression whiteSpace? (EQ | NEQ | LT | GT | LEQ | GEQ | LIKE | IS) whiteSpace? expression    # relationalOp
    | NOT whiteSpace? expression                                                                    # logicalNotOp
    | expression whiteSpace? AND whiteSpace? expression                                             # logicalAndOp
    | expression whiteSpace? OR whiteSpace? expression                                              # logicalOrOp
    | expression whiteSpace? XOR whiteSpace? expression                                             # logicalXorOp
    | expression whiteSpace? EQV whiteSpace? expression                                             # logicalEqvOp
    | expression whiteSpace? IMP whiteSpace? expression                                             # logicalImpOp
    | literalExpression                                                                             # literalExpr
    // MS-VBAL 3.3.5.2: Date is a <reserved-name> as well as a <reserved-type-identifier>, and a value is what it names in an expression - the Date property
    // of the library - as a simple name like any other; a type is no value, and only follows TypeOf...Is, where an intrinsic type is no type it can be.
    | {!IsTokenType(TokenTypeAtRelativePosition(2),LPAREN) && !IsTokenType(TokenTypeAtRelativePosition(1),DATE)}? builtInType   # builtInTypeExpr
    | lExpression                                                                                   # lExpr
;

// 5.6.5 Literal Expressions
literalExpression :
    numberLiteral
    | DATELITERAL
    | STRINGLITERAL
    | literalIdentifier typeHint?
;

literalIdentifier : booleanLiteralIdentifier | objectLiteralIdentifier | variantLiteralIdentifier;
booleanLiteralIdentifier : TRUE | FALSE;
objectLiteralIdentifier : NOTHING;
variantLiteralIdentifier : EMPTY | NULL;

lExpression :
    lExpression LPAREN whiteSpace? argumentList whiteSpace? RPAREN                                                  # indexExpr
    | lExpression mandatoryLineContinuation? DOT mandatoryLineContinuation? printMethod (whiteSpace outputList)?    # objectPrintExpr
    | lExpression mandatoryLineContinuation? DOT mandatoryLineContinuation? unrestrictedIdentifier                  # memberAccessExpr
    | lExpression mandatoryLineContinuation? dictionaryAccess mandatoryLineContinuation? unrestrictedIdentifier     # dictionaryAccessExpr
    | ME                                                                                                            # instanceExpr
    | identifier                                                                                                    # simpleNameExpr
    | DOT mandatoryLineContinuation? unrestrictedIdentifier                                                         # withMemberAccessExpr
    | dictionaryAccess mandatoryLineContinuation? unrestrictedIdentifier                                            # withDictionaryAccessExpr
    | lExpression mandatoryLineContinuation whiteSpace? LPAREN whiteSpace? argumentList whiteSpace? RPAREN          # whitespaceIndexExpr
    // blanks before the argument list (MS-VBAL 3.3: a token takes the white space before it), so `x = F (2)` calls F with 2. The last alternative, of
    // the lowest precedence: VBABaseParser enters lExpression above it as the callee of a call statement, where `F (2)` is F called with (2). Keep it last.
    | lExpression whiteSpace LPAREN whiteSpace? argumentList whiteSpace? RPAREN                                      # whitespaceIndexExpr
;

//This is a hack to allow attaching identifier references for default members to the exclaramtion mark.
dictionaryAccess : EXCLAMATIONPOINT;

// 3.3.5.3 Special Identifier Forms
builtInType : 
    baseType
    | L_SQUARE_BRACKET whiteSpace? baseType whiteSpace? R_SQUARE_BRACKET
    | OBJECT
    | L_SQUARE_BRACKET whiteSpace? OBJECT whiteSpace? R_SQUARE_BRACKET
;

// 5.6.13.1 Argument Lists
// an argument can be missing, so a list always has at least one: empty parentheses are a list of one missing argument, and a list is never left out where
// it is written.
argumentList : whiteSpace? argument (whiteSpace? COMMA whiteSpace? argument)* whiteSpace?
;

requiredArgument : argument;
argument :
    positionalArgument
    | namedArgument
    | missingArgument
;

positionalArgument : argumentExpression;
namedArgument : unrestrictedIdentifier whiteSpace? ASSIGN whiteSpace? argumentExpression;
missingArgument : ;

argumentExpression :
    BYVAL whiteSpace expression
    | addressOfExpression
    // Special case for redim statements: `x(lower To upper)`. The resolver doesn't have to deal with this because it is "picked apart" in the redim statement.
    // The bounds are the plain expression's alternative, To and the upper bound following it or not: as alternatives of their own, both begin with an
    // expression, and telling them apart reads to the end of it - an argument nested in n calls was read again for each of them.
    | expression (whiteSpace TO whiteSpace upperBoundArgumentExpression)?
;

upperBoundArgumentExpression : expression;

// 5.6.16.8   AddressOf Expressions 
addressOfExpression : ADDRESSOF whiteSpace expression;

keyword : 
      ABS
    | ALIAS
    | ANY
    | ARRAY
    | ATTRIBUTE
    | BEGIN
    | BEGINPROPERTY
    | BOOLEAN
    | BYREF
    | BYTE
    | BYVAL
    | CBOOL
    | CBYTE
    | CCUR
    | CDATE
    | CDBL
    | CDEC
    | CINT
    | CLASS
    | CLNG
    | CLNGLNG
    | CLNGPTR
    | CSNG
    | CSTR
    | CURRENCY
    | CVAR
    | CVERR
    | DATABASE
    | DATE
    | DEBUG
    | DOEVENTS
    | DOUBLE
    | END
    | ENDPROPERTY
    | FALSE
    | FIX
    | IN
    | INPUTB
    | INT
    | INTEGER
    | LBOUND
    | LEN
    | LEN
    | LENB
    | LIB
    | LONG
    | LONGLONG
    | LONGPTR
    | ME
    | MID
    | MIDB
    | NOTHING
    | NULL
    | OBJECT
    | OPTIONAL
    | PARAMARRAY
    | PRESERVE
    | PSET
    | PTRSAFE
    | SGN
    | SINGLE
    | SPC
    | STRING
    | TAB
    | TEXT
    | THEN
    | TO
    | TRUE
    | UBOUND
    | UNTIL
    | VARIANT
    | VERSION
    | WITHEVENTS
    | STEP
    | ON_ERROR
    | ERROR
    | APPEND
    | BINARY
    | OUTPUT
    | RANDOM
    | RANDOMIZE
    | ACCESS
    | READ
    | WRITE
    | READ_WRITE
    | SHARED
    | LOCK_READ
    | LOCK_WRITE
    | LOCK_READ_WRITE
    | LINE_INPUT    
    | RESET
    | WIDTH
    | PRINT
    | GET
    | PUT
    | CLOSE
    | INPUT
    | LOCK
    | OPEN
    | SEEK
    | UNLOCK
    | WRITE
    | NAME
;

markerKeyword : AS;

statementKeyword :
    CALL
    | CASE
    | CIRCLE
    | CONST
    | DECLARE
    | DEFBOOL
    | DEFBYTE
    | DEFCUR
    | DEFDATE
    | DEFDBL
    | DEFINT
    | DEFLNG
    | DEFLNGLNG
    | DEFLNGPTR
    | DEFOBJ
    | DEFSNG
    | DEFSTR
    | DEFVAR
    | DIM
    | DO
    | ELSE
    | ELSEIF
    | ENUM
    | ERASE
    | EVENT
    | EXIT
    | EXIT_DO 
    | EXIT_FOR 
    | EXIT_FUNCTION 
    | EXIT_PROPERTY 
    | EXIT_SUB
    | END_SELECT
    | END_WITH
    | FOR
    | FRIEND
    | FUNCTION
    | GLOBAL
    | GOSUB
    | GOTO
    | IF
    | IMPLEMENTS
    | LET
    | LOOP
    | LSET
    | NEXT
    | ON
    | OPTION
    | PRIVATE
    | PSET
    | PUBLIC
    | RAISEEVENT
    | REDIM
    | REM
    | RESUME
    | RETURN
    | RSET
    | SCALE
    | SELECT
    | SET
    | STATIC
    | STOP
    | SUB
    | TYPE
    | WEND
    | WHILE
    | WITH
;

endOfLine :
    whiteSpace? NEWLINE
    | whiteSpace? commentOrAnnotation
;

// We expect endOfStatement to consume all trailing whitespace blank statements.
// We have to special case the end of file since infiniftly mant EOF tokens can be consumed at the end of file.
endOfStatement :
    individualNonEOFEndOfStatement+ | whiteSpace? EOF
;

// we expect endOfStatement to consume all trailing whitespace
individualNonEOFEndOfStatement :
	  endOfLine whiteSpace? 
	| whiteSpace? COLON whiteSpace?
;

// a comment that begins with an annotation list is read as a comment here, and its annotations by a parse of their own (annotationLine).
commentOrAnnotation :
    (remComment
    | comment) 
    // all comments must end with a logical line. See VBA Language Spec 3.3.1
    (NEWLINE | EOF)
;
remComment : REM whiteSpace? commentBody;
comment : SINGLEQUOTE commentBody;
commentBody : (~NEWLINE)*;
// an annotation line is a comment (RD-VBAL 3.0.1.1) that annotationLine reads up to its first colon, in a parse of the comment's tokens on their own
// (AnnotationLineReader); of a line it does not read whole, the annotations are the longest run of its first tokens that it reads, and the tokens after them
// are left over. No rule of a module reads an annotation list: an expression followed by any token there would let SLL prediction end every expression of the
// module before any token, which changes how invalid statements are recovered. A comma after the last annotation is its list's: '@A ("x"), is @A with the
// argument "x".
annotationLine : annotationList whiteSpace? EOF;
annotationList : SINGLEQUOTE AT annotation (whiteSpace? COMMA? whiteSpace? AT annotation)* (whiteSpace? COMMA)?;
annotation : annotationName annotationArgList?;
annotationName : unrestrictedIdentifier;
// the arguments, in parentheses or after a blank; a closing parenthesis left out ends them where the next token does not continue them. Parentheses
// after a blank enclose the arguments where the line ends after them ('@A ("x")), and begin the first argument where it goes on ('@TestCase (1), 2).
annotationArgList :
    whiteSpace? LPAREN whiteSpace? annotationArgs? (whiteSpace? RPAREN)?
    | whiteSpace annotationArgs
;
// an argument can be left out before a later one ('@Service , "T"); a comma after the last argument writes none.
annotationArgs :
    annotationArg (whiteSpace? COMMA annotationArgOrOmitted)*
    | omittedAnnotationArg (whiteSpace? COMMA annotationArgOrOmitted)+
;
annotationArgOrOmitted : whiteSpace? annotationArg | omittedAnnotationArg;
omittedAnnotationArg : ;
annotationArg : expression;

mandatoryLineContinuation : WS* LINE_CONTINUATION WS*;
whiteSpace : (WS | LINE_CONTINUATION)+;