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

**RD-VBA follows MS-VBA:** an item of an object that a `Variant` holds (`d("k")`, `c(1)`) is read by the object's default
member, and what `Input #` reads for it is dropped. The item keeps its value, and a key a `Dictionary` doesn't have is
made. The item is read as the targets are resolved, so the key is made even when the read then runs past the end of
the file. **MS-VBAL §5.4.5.10** makes such a target invalid. For a variable declared `Object` or as a class, it is
[`VBC09333`](../diagnostics/vbc09333.md) (`VariableRequired`).

> [!NOTE]
> **Not implemented.** An item reached through an array element (`a(0)("k")`) is not read and dropped as in MS-VBA. A
> key that is not a number is error 13, and with a number as the key the item is assigned.

An item ends with its closing `"`, or, written without quotes, before a comma or a line end. `Input #` reads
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

An item that starts with a number ends at its first space, tab, comma or line end. What follows the number up to there is
dropped, and the next item starts after the blank:

|Item|Number read|What the next item starts at|
|---|---|---|
|`1 2`|`1`|`2`|
|`12abc,7`|`12`|`7`|
|`12abc def`|`12`|`def`|
|`1.2.3`|`1.2`|the next line|
|`12/31/1999`|`12`|the next line|
|`1e`, `1-`|`1`|the next line|

**RD-VBA differs from MS-VBAL:** **MS-VBAL §5.4.5.10** makes a number of digits and the characters `.`, `e`, `E`, `+` and `-`, and
let-coerces their text to the declared type, so that a `Variant` would hold a `String`. The next item starts at the first
other character. It says nothing of an item that starts with no number. RD-VBA follows MS-VBA (recorded in Excel): a `Variant` holds a
number, the text after a number is dropped up to a blank or a comma, `d`, `&H`, `&O` and a type-declaration character are part of a
number, and an item with no number is `0` in a numeric variable. An item that starts with a decimal number is error 6 in a `Boolean`
whatever follows the number, and one with a type-declaration character, `&H` or `&O` is converted.

#### Into a numeric variable

The variable is assigned the number converted to its type: `1.5` and `2.5` are `2` in an `Integer`. A number that is too large is
error 6 (`Overflow`), and the variable keeps its value. An item that starts with no number (`abc`, `$5`, `(5)`, `&H`) is `0`,
with no error, and ends at its first blank too: `- 5` is `0`, then `5`.

A hexadecimal or octal number is the one `Val` reads
([**RD-VBAL §6.1.2.3** Conversion Module](rd-vbal.6.1.2.3.conversion-module.md)): `&HFFFF` is `-1`, and `&H123456789`
is its low 32 bits, converted to the variable's type. An exponent past the range of a `Long` makes the number `0`:
`1e99999999999` is `0`, where `1e400` is error 6.

#### Into a Variant

The `Variant` is assigned a number of the type its text gives it. The type goes by the number's value, so zeros
before it or at the end of its decimals don't count.

|Number|Type|
|---|---|
|Whole (`7`, `007`, `1.0`)|The first of `Integer`, `Long`, `Double` (up to 15 digits) and `Decimal` that holds it; a `Double` when it is too large for a `Decimal`.|
|With a fraction (`1.5`, `1.23456`)|`Currency` when it has up to four decimals and is in the range of one, otherwise `Decimal`, rounded to the digits it holds.|
|With an exponent (`1e3`, `1d2`)|`Double`.|
|`&H` or `&O`|`Integer` when it converts to one, otherwise `Long`: `&HFFFF` and `&HFFFFFFFF` are both the `Integer` `-1`, `&H12345` is a `Long`, and `&H123456789` is the `Integer` of its low 16 bits.|

An item that starts with no number is a `String`: all of its text up to the comma or the line end, spaces included (`- 5`). So is a
number that no type holds, such as `1e400`.

#### Type-declaration characters

A number followed by `%`, `&`, `^`, `!`, `#` or `@` has the type of the character: `5&` is a `Long`, and `1.5!` a `Single`. A number that
the type doesn't hold is a `String` in a `Variant`, and an error in a numeric variable, whatever the variable's type:

|Number|Error|
|---|---|
|Out of the type's range (`40000%`)|6 (`Overflow`)|
|With decimals that `%`, `&`, `^` or `@` doesn't hold (`1.5%`, `1.23456@`)|13 (`Type mismatch`)|

#### Into a Boolean

A `Boolean` is `True` for `#TRUE#`. For an item written without quotes or `#`, it depends on what the item starts with:

|Item starts with|Result|
|---|---|
|A decimal number, `1` and `0` included (`1.5`, `1e2`, `12abc`)|Error 6 (`Overflow`), and the variable keeps its value.|
|A hexadecimal or octal number, or one with a type-declaration character (`&H1`, `5%`)|The number converted: `True` unless it is zero.|
|No number (`abc`, `$5`, `- 5`, `True` without its `#`)|`False`|

The item goes on to its comma or the line end, blanks included.

## Implementation

|Name|Role|
|---|---|
|[IFileChannelInput](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannelInput.html)|The character input surface of a channel, shared with `Line Input #` ([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)).|
|`InputNumber`|Reads the number an item starts with.|
|`LetAssignmentEvaluator.ResolveTarget`|Evaluates the subscripts of a target before the first field is read.|
|`LetAssignmentEvaluator.AssignResolved`|Let-assigns each field to its resolved target.|
