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
