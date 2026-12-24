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
characters `Input #` reads depends on the declared type of the target.

`Input #` first resolves every target, left to right: it evaluates the subscripts of each array element, and a subscript
out of range is error 9 before anything is read. Then, for each target in turn, it:

1. Takes the target's declared type.
2. Reads the target's field from the file, through the channel's character input surface.
3. Let-assigns what it read to the target, at the subscripts it evaluated.

What starts with a `#` is read up to the next comma or the end of the line. A comma between two `#` ends it too: `#Jan 2, 2020#` is read as `#Jan 2`.

MS-VBA gives these values (recorded in Excel, where the Short Date is `yyyy-MM-dd`):

|Text|`Date`|`Variant`|`String`|
|---|---|---|---|
|A date or a time between two `#`: `#12/31/1999#`, `#Jan 2 2020#`, `#1.5#` (1:05 AM)|The date|The date|The text, with its `#`|
|`#TRUE#`, `#NULL#`, `#ERROR 5#`|Error 13|`True`, `Null`, `Error 5`|The text, with its `#`|
|Other text: `#abc#`, `#36525#`, `#1999-12-31`, `#1999-12-31#x`|Error 13|The text, with its `#`|The text, with its `#`|

A variable of a numeric type is set to 0, whatever the text. A `Boolean` is `True` for `#TRUE#` and `False` for `#FALSE#`.
Any other text that starts with a `#`, a date, `#NULL#` and `#ERROR 5#` included, is error 13.

The text between the two `#` is a date or a time when `IsDate` says that it is one, and it is read by the same regional settings
([**RD-VBAL §5.5.1.2** Runtime semantics](rd-vbal.5.5.1.2.runtime-semantics.md#reading-a-string-as-a-number-or-a-date)). A number alone is not, though
`CDate` converts it. A year below 100 is in the window of `TwoDigitYearMax`, zeros before it or not: `#0099-12-31#` is in 1999. A date with no year is
in the current year.

After an error, the variable keeps its value. Text that doesn't start with a `#` is error 6 in a `Date`.

**RD-VBA differs from MS-VBAL:** **MS-VBAL §5.4.5.10** processes each variable of the list in turn. MS-VBA resolves
every target first, and RD-VBA follows it: in `Input #1, i, a(i)`, the `i` of before the statement selects the element.

**RD-VBA follows MS-VBA:** a member of an object written without arguments (`c.Field`, `c.Name`) is not a target. It is
[`VBC09333`](../diagnostics/vbc09333.md) (`VariableRequired`).

## Implementation

|Name|Role|
|---|---|
|[IFileChannelInput](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannelInput.html)|The character input surface of a channel, shared with `Line Input #` ([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).|
|`LetAssignmentEvaluator.ResolveTarget`|Evaluates the subscripts of a target before the first field is read.|
|`LetAssignmentEvaluator.AssignResolved`|Let-assigns each field to its resolved target.|
