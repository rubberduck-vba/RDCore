# 5.4.5.6 Line Input Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.5.6** Line Input Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/dab5496c-a151-4d69-adc4-bb5effc066e9).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[KeywordStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.KeywordStatementNode.html)|`Simple`|`Token`: `"Line Input"` ([Tokens](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Tokens.html)`.LineInput`).|

See [**RD-VBAL §3.4.3** File Statements](rd-vbal.3.4.3.file-statements.md).

## Runtime Semantics

`Line Input #` reads from the channel's character input surface. It Let-assigns what it reads to its target, as
**MS-VBAL §5.4.5.6** specifies.

`Line Input #` resolves its target with the same target resolution the Let assignment statement uses
([**RD-VBAL §5.4.3.8** Let Statement](rd-vbal.5.4.3.8.let-statement.md)).

**RD-VBA follows MS-VBA:** an item of an object that a `Variant` holds (`d("k")`) is read by the object's default
member, and the line read for it is dropped. The item keeps its value, and a key a `Dictionary` doesn't have is made.
The item is read before the line, so the key is made when no line is left (error 62). **MS-VBAL §5.4.5.6** makes such a
target invalid.

> [!NOTE]
> **Not implemented.** For a variable declared `Object`, MS-VBA refuses such a target (`Variable required`). RD-VBA
> stores the line in the item. It also stores it in an item reached through an array element (`a(0)("k")`).

A line ends at CR LF, at a CR alone or at a line feed alone.

**RD-VBA differs from MS-VBA:** in MS-VBA (recorded in Excel) a line feed alone ends no line, and a file whose lines end
with it is read as one line. RD-VBA ends the line there, on purpose: it runs on Linux, where text files end their lines
that way.

## Implementation

|Name|Role|
|---|---|
|[IFileChannelInput](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannelInput.html)|The character input surface of a channel, shared with `Input #` ([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).|
|`LetAssignmentEvaluator.Assign`|Let-assigns the line to a variable (also named through its module), an array element or a record's field.|
