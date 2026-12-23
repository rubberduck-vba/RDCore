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

### Numbers

An item written without quotes or `#`, read into a numeric variable or a `Variant`, is read as the number it starts with.
The decimal sign is a point, whatever the regional settings. `e` and `d` start an exponent, `&H` and `&O` a hexadecimal or
octal number, and a type-declaration character may end the number.

A space right after the number ends the item, and the next item starts after the space. Any other text after the
number is dropped, up to the comma or the line end.

|Item|Number read|What the next item starts at|
|---|---|---|
|`1 2`|`1`|`2`|
|`12abc,7`|`12`|`7`|
|`1.2.3`|`1.2`|the next line|
|`12/31/1999`|`12`|the next line|
|`1e`, `1-`|`1`|the next line|

A numeric variable is assigned the number converted to its type: `1.5` and `2.5` are `2` in an `Integer`. A number that is too
large is error 6 (`Overflow`), and the variable keeps its value. An item that starts with no number (`abc`, `$5`, `(5)`) is `0`,
with no error. A sign followed by a space is such an item, and the space ends it: `- 5` is `0`, then `5`.

A `Variant` is assigned a number of the type its text gives it:

|Number|Type|
|---|---|
|Whole (`7`, `007`, `1.0`)|The first of `Integer`, `Long`, `Double` (up to 15 digits) and `Decimal` that holds it; a `Double` when it is too large for a `Decimal`.|
|With a fraction (`1.5`, `1.23456`)|`Currency` when it has up to four decimals and is in the range of one, otherwise `Decimal`.|
|With an exponent (`1e3`, `1d2`)|`Double`. A number too large for one (`1e400`) is a `String`.|
|`&H` or `&O`|`Integer`: `&HFFFF` and `&HFFFFFFFF` are both `-1`. With `&` after it, `Long`: `&HFFFF&` is `65535`.|
|Whole, with `%`, `&`, `!`, `#`, `@` or `^`|The type of the character: `5&` is a `Long`.|

An item that starts with no number is a `String` in a `Variant`: all of its text up to the comma or the line end, spaces included
(`- 5`).

A `Boolean` is `True` for `#TRUE#` and `False` for any other text. A number, `1` and `0` included, is error 6.

> [!NOTE]
> **Not implemented.** A `Variant` is assigned these numbers as a `String`, and a numeric variable the last two as a `String`
> converted to its type:
>
> - a whole number written with more than 15 digits, of which no more than 15 are left without the zeros at either end
>   (`1000000000000000`);
> - a fraction written with more than four decimals, of which no more than four are left without the last zeros (`1.50000`), or
>   with more digits than a `Decimal` holds;
> - a number whose exponent makes it too small for a `Double` (`1e-400`);
> - an `&H` or `&O` number that no `Integer` holds (`&H12345`), has lowercase letters, or is followed by other text or a type-declaration
>   character other than `&`;
> - a number whose type-declaration character names a type that doesn't hold it (`40000%`), or that follows a fraction or an
>   exponent (`1.5!`), or is followed by other text (`5%%`).

**RD-VBA differs from MS-VBAL:** **MS-VBAL §5.4.5.10** makes a number of digits and the characters `.`, `e`, `E`, `+` and `-`, and
let-coerces their text to the declared type, so that a `Variant` would hold a `String`. The next item starts at the first
other character. It says nothing of an item that starts with no number. RD-VBA follows MS-VBA (recorded in Excel): a `Variant` holds a
number, the text after a number is dropped up to a comma, `d`, `&H`, `&O` and a type-declaration character are part of a
number, and an item with no number is `0` in a numeric variable.

## Implementation

|Name|Role|
|---|---|
|[IFileChannelInput](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannelInput.html)|The character input surface of a channel, shared with `Line Input #` ([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).|
|`InputNumber`|Reads the number an item starts with.|
|`LetAssignmentEvaluator.ResolveTarget`|Evaluates the subscripts of a target before the first field is read.|
|`LetAssignmentEvaluator.AssignResolved`|Let-assigns each field to its resolved target.|
