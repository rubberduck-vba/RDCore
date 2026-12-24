# 5.4.5.2 Close and Reset Statements

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.5.2** Close and Reset Statements](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/73ef1ac2-4da7-4cda-b2a3-5984a8649ded).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[KeywordStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.KeywordStatementNode.html)|`Simple`|`Token`: `Close` or `Reset`.|

See [**RD-VBAL §3.4.3** File Statements](rd-vbal.3.4.3.file-statements.md).

## Static Semantics

Each file number of a `Close` must have a scalar declared type
([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md#static-semantics)). `Reset` takes no operand.

## Runtime Semantics

|Statement|Effect|
|---|---|
|`Reset`, or `Close` with no file number|Closes every open channel.|
|`Close` with file numbers|Closes the channel of each number, in the order written. A number under which no file is open is not an error.|

Each file number is evaluated as [**RD-VBAL §5.4.5.1.1** File Numbers](rd-vbal.5.4.5.1.open-statement.md#54511-file-numbers)
says.

- Every number is evaluated and Let-coerced before the first channel is closed: an error there closes nothing.
- 0 and 512 are ignored. MS-VBAL gives run-time error 52 for them.
- Any other number outside 1 to 511 stops the statement: the channels named before it are closed.

## Implementation

Like every file statement, `Close` and `Reset` run through the session's file-channel shim,
[IFileChannels](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannels.html)
([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).
