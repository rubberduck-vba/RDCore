# 5.4.5.1 Open Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.5.1** Open Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/29a62f38-5bf6-4e08-9dae-0094e377058b).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[OpenStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.OpenStatementNode.html)|`Simple`|`Mode`, `Access` and `Lock` are keyword choices, not expressions. They are typed [VBFileMode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.VBFileMode.html), [VBFileAccessMode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.VBFileAccessMode.html) and [VBFileLockMode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.VBFileLockMode.html).|

See [**RD-VBAL §3.4.3** File Statements](rd-vbal.3.4.3.file-statements.md).

## Runtime Semantics

The session's file-channel shim holds the numbered channels `Open` opens. Each channel records the mode it was
opened under ([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).

The statement/mode/access table of **MS-VBAL §5.4.5.1** is held once, for every file statement; see
[**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md).

A `Random` channel whose `Open` statement declares no `Len` clause counts positions in 128-byte records
(**MS-VBAL §5.4.5.1**); see [**RD-VBAL §5.4.5.11** Put Statement](rd-vbal.5.4.5.11.put-statement.md).

### The End of an `Input` File

A file open `For Input` ends at its first byte 26 (Ctrl+Z), if it has one, as in **MS-VBA**. `EOF` is
`True` there, and `Line Input #`, `Input #`, `Input` and `InputB` read nothing from the byte on: a read past it is error
[62](../diagnostics/vbr00062.md), _Input past end of file_ (recorded in Excel, but for `InputB`).

`LOF` still counts the whole file. `Binary` reads the byte as any other, and `Append` writes after the whole file, the byte
kept.

### Errors

|`Open`|Run-time error|
|---|---|
|The folder the file would be in does not exist.|[76](../diagnostics/vbr00076.md), _Path not found_|
|`Input` of a file that does not exist, in a folder that does.|[53](../diagnostics/vbr00053.md), _File not found_|
|`Input` of a path that ends in a separator, as of a folder that does not exist.|53|
|`Input` of a file on a network share that does not exist.|53|
|The path is a zero-length `String`.|76|
|The path names a folder.|[75](../diagnostics/vbr00075.md), _Path/File access error_|
|The file refuses the access asked for, as a read-only file does for `Output` and `Append`, and for `Binary` and `Random` with an `Access` clause that writes.|75|
|The system refuses otherwise, as for a file another process holds.|75|
|The file is open already under another number, unless both are `Input`, or each is `Binary` or `Random`.|[55](../diagnostics/vbr00055.md), _File already open_|

Two paths that name the same file are one file. Where they differ by capitals alone, the file system decides.

**RD-VBA differs from MS-VBAL:** MS-VBAL gives error 75 for any file that cannot be created, and 70 for a file
another process holds. MS-VBAL refuses `Output` or `Append` of an open file. RD-VBA also refuses the other pairs of
modes in the table, as MS-VBA does.

A read-only file opens `For Binary` or `For Random` with no `Access` clause, as in **MS-VBA** (recorded in Excel). `Get` reads it, and `Put` raises
error 75.

## Implementation

|Name|Role|
|---|---|
|[IFileChannels](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannels.html)|Holds the numbered channels, each with the mode it was opened under.|
|`FileStatementAccess`|Holds **MS-VBAL §5.4.5.1**'s statement/mode/access table.|

## 5.4.5.1.1 File Numbers

This section corresponds to [**MS-VBAL §5.4.5.1.1** File Numbers](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/38cf0628-c62b-4cb5-be3e-865600a9bc59).

A file number is the expression that names a channel in a file statement.

### Static Semantics

Its declared type must be scalar
([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md#static-semantics)).

### Runtime Semantics

The value is Let-coerced to `Integer`. In every statement that takes a file number, an error raised by the expression or by the coercion is raised as it is:

|Value|Run-time error|
|---|---|
|A number outside -32768 to 32767|[6](../diagnostics/vbr00006.md), _Overflow_|
|A `String` that is not a number|[13](../diagnostics/vbr00013.md), _Type mismatch_|
|`Null`|[94](../diagnostics/vbr00094.md), _Invalid use of Null_|

**RD-VBA differs from MS-VBAL:** MS-VBAL gives error 52 for a value that cannot be coerced. RD-VBA does as MS-VBA does.

[Run-time error 52](../diagnostics/vbr00052.md), _Bad file name or number_, is raised when:

- the number is outside 1 to 511 (`Close` [ignores 0 and 512](rd-vbal.5.4.5.2.close-and-reset-statements.md#runtime-semantics)),
- the statement is neither `Open` nor `Close` and no file is open under the number.
