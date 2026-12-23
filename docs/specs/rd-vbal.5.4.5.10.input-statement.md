# 5.4.5.10 Input Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.5.10** Input Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/f41b8636-a3f5-4501-b1a9-78058017c232).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[KeywordStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.KeywordStatementNode.html)|`Simple`|`Token`: `Input`.|

See [**RD-VBAL §3.4.3** File Statements](rd-vbal.3.4.3.file-statements.md).

## Runtime Semantics

`Input #` reads the text format `Write #` writes: a `String` is a quoted string, and the format includes the tokens
`#TRUE#`, `#NULL#`, `#ERROR n#` and `#yyyy-mm-dd hh:mm:ss#`. See
[**RD-VBAL §5.4.5.9** Write Statement](rd-vbal.5.4.5.9.write-statement.md) for the format.

A target is a variable (also named through its module), an array element or a record's field. `Input #` assigns it
as a Let assignment does ([**RD-VBAL §5.4.3.8** Let Statement](rd-vbal.5.4.3.8.let-statement.md)). The number of
characters `Input #` reads depends on the declared type of the target. For each target in turn, `Input #`:

1. Takes the target's declared type, without evaluating the target.
2. Reads the target's field from the file, through the channel's character input surface.
3. Let-assigns what it read to the target, as **MS-VBAL §5.4.5.10** specifies.

**RD-VBA follows MS-VBA:** a member of an object written without arguments (`c.Field`, `c.Name`) is not a target. It is
[`VBC09333`](../diagnostics/vbc09333.md) (`VariableRequired`).

## Implementation

|Name|Role|
|---|---|
|[IFileChannelInput](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannelInput.html)|The character input surface of a channel, shared with `Line Input #` ([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).|
|`LetAssignmentEvaluator.Assign`|Let-assigns each field to its target.|
