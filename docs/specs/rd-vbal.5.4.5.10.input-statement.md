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

**RD-VBA differs from MS-VBAL:** **MS-VBAL §5.4.5.10** processes each variable of the list in turn. MS-VBA resolves
every target first, and RD-VBA follows it: in `Input #1, i, a(i)`, the `i` of before the statement selects the element.

**RD-VBA follows MS-VBA:** a member of an object written without arguments (`c.Field`, `c.Name`) is not a target. It is
[`VBC09333`](../diagnostics/vbc09333.md) (`VariableRequired`).

**RD-VBA follows MS-VBA:** an item of an object that a `Variant` holds (`d("k")`, `c(1)`) is read by the object's default
member, and what `Input #` reads for it is dropped. The item keeps its value, and a key a `Dictionary` doesn't have is
made. The item is read as the targets are resolved, so the key is made even when the read then runs past the end of
the file. **MS-VBAL §5.4.5.10** makes such a target invalid. For a variable declared `Object` or as a class, it is
[`VBC09333`](../diagnostics/vbc09333.md) (`VariableRequired`).

> [!NOTE]
> **Not implemented.** An item reached through an array element (`a(0)("k")`) is not read and dropped as in MS-VBA. A
> key that is not a number is error 13, and with a number as the key the item is assigned.

An item ends with its closing `"` or `#`, or, written without either, before a comma or a line end. `Input #` reads
what follows with the item:

- the spaces after the item;
- then a comma, and nothing after it, or the line end (CR LF, a CR alone or a line feed alone). `EOF` is `True` after the
  last item of an Input file and its line end.

**RD-VBA differs from MS-VBA:** in MS-VBA (recorded in Excel) a line feed alone ends no line: `ab`, a line feed and `cd`
are one item. RD-VBA ends the line there, on purpose: the line feed ends the item and is read with it, and an empty line
that ends with one is an empty item. RD-VBA runs on Linux, where text files end their lines that way.

An empty line is an empty item, whatever the type of its target, and so is what follows a comma at the end of a line. The
target is assigned the default value of its declared type: `""` for a `String`, `0` for a number, day `0` for a `Date`,
`Empty` for a `Variant`.

**RD-VBA differs from MS-VBAL:** **MS-VBAL §5.4.5.10** doesn't say that the line end after an item is read, has no
empty item for an empty line, and gives error 6 for every `Date` item that doesn't start with `#`. RD-VBA follows
MS-VBA: it reads the line end with the item, and an empty line gives a `Date` day `0`.

## Implementation

|Name|Role|
|---|---|
|[IFileChannelInput](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannelInput.html)|The character input surface of a channel, shared with `Line Input #` ([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).|
|`LetAssignmentEvaluator.ResolveTarget`|Evaluates the subscripts of a target before the first field is read.|
|`LetAssignmentEvaluator.AssignResolved`|Let-assigns each field to its resolved target.|
