# 5.4.5.11 Put Statement

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §5.4.5.11** Put Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/46eeacb8-7a06-4ec8-9736-eea42de4eeca).

## Syntax

|AST node|Instruction kind(s)|Notes|
|---|---|---|
|[KeywordStatementNode](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.AST.Statements.KeywordStatementNode.html)|`Simple`|`Token`: `Put`.|

See [**RD-VBAL §3.4.3** File Statements](rd-vbal.3.4.3.file-statements.md).

## Runtime Semantics

`Put` writes through the record surface of a file channel, which it shares with `Get`
([**RD-VBAL §5.4.5** File Statements](rd-vbal.5.4.5.file-statements.md)). This section describes the record
format and record positioning of both statements; see also
[**RD-VBAL §5.4.5.12** Get Statement](rd-vbal.5.4.5.12.get-statement.md).

### Record Format

`Put` and `Get` use **MS-VBAL §5.4.5.11**'s Variant type descriptors and binary widths. The record format is a wire
format rather than a behaviour.

The record format follows MS-VBA's, so that a file RD-VBA writes is a file MS-VBA reads.

|Data|In a record|
|---|---|
|`Boolean`|Two bytes. `True` is `FF FF`.|
|`String`, in `Random` mode|Carries a two-byte length prefix.|
|`String`, in `Binary` mode|Carries no length prefix. A `String` that a `Variant` holds, an array element and a UDT field carry one.|
|`Variant`|Preceded by its two-byte type descriptor.|
|A `LongPtr`: a variable, a field or an array element|As a `LongLong`, eight bytes, in a 64-bit environment; as a `Long`, four bytes, in a 32-bit one (**MS-VBAL §2.2**). A `Variant` that holds one, or an array of them, has the descriptor of that type.|
|A `Variant` that holds a `Byte`|The descriptor `vbByte` (`11 00`), then the one byte.|
|An array variable, in `Binary` mode|Its elements, the first subscript varying fastest. A `String` element carries a two-byte length prefix; a `Variant` element, its descriptor. An array that was never sized writes nothing.|
|A resizable array variable, in `Random` mode|Its number of dimensions (two bytes), then the element count and lower bound of each dimension (four bytes each), the last dimension first, then its elements.|
|A fixed-size array variable, in `Random` mode|Its elements.|
|A record longer than the `Len` of a `Random` channel|Nothing: error 59, as in MS-VBA (recorded in Excel).|
|A `Variant` that holds an object, or `Nothing`|No record: error 13, as in MS-VBA (recorded in Excel) - once its descriptor, `vbObject` (`09 00`), is written in `Binary` mode; nothing is written in `Random` mode. A variable declared as an object, or a UDT with one in it, is a compile error.|
|A variable or a field of an `Enum`|The `Long` it holds, four bytes ([**RD-VBAL §5.2.3.4**](rd-vbal.5.2.3.module-declarations.md#5234-enum-declarations)).|
|A UDT|Each member of the UDT, in declaration order, recursively through a nested UDT (see [User-Defined Types](#user-defined-types)).|

### User-Defined Types

**MS-VBAL §5.4.5.11** and
[**MS-VBAL §5.4.5.12** Get Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/60c6f92b-d1fc-484b-91d1-6ba5246334b4)
say "the value of each member of the UDT is written to the file... in the order in which the members are
declared". `Put` writes, and `Get` reads, each member of a UDT in declaration order, recursively through a nested
UDT.

UDT field declaration order is the order `Put` writes a record in
([**RD-VBAL §2.5.2.1.3** User-Defined Type (UDT) Values](rd-vbal.2.5.2.1.3.udt-values.md)).

`Put #1, , myRecord` and `Get #1, , myRecord` serialize and deserialize a whole UDT in one statement.

`Put` and `Get` move the serialized size of a UDT: its fields concatenated, with no padding.

> Memory widths of UDT fields are not file widths. See
> [**RD-VBAL §2.5.2.1.3** User-Defined Type (UDT) Values](rd-vbal.2.5.2.1.3.udt-values.md) for the in-memory side.

|UDT field|In a record|
|---|---|
|Variable-length `String`|A two-byte length prefix, then its characters, in `Random` and `Binary` mode alike.|
|Fixed-length `String`|Its characters in ANSI, padded with spaces or cut to its length. No length prefix.|

### Record Positioning

MS-VBAL leaves two gaps in record positioning, and RD-VBA names its choice for each:

|Gap|RD-VBA's choice|
|---|---|
|The record length of a `Random` channel opened without a `Len` clause|The channel counts positions in 128-byte records.|
|The byte position of record 1|Record number 1 is byte 0 of the file.|

**Record length.** A `Random` channel whose `Open` statement declared no `Len` clause counts positions in 128-byte
records
([**MS-VBAL §5.4.5.1** Open Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/29a62f38-5bf6-4e08-9dae-0094e377058b)).
A longer record is error 59, as with a `Len` clause.

**Record 1.** **MS-VBAL §5.4.5.11** says the file position becomes "exactly `<record-number>` number of bytes
from the start". It also defaults the `Put` record number to the current file-pointer-position, which
[**MS-VBAL §5.4.5.3** Seek Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/fec0271d-31ed-4e3d-bff4-13f3b7f09f3b)
counts from 1.

The record number and the file-pointer-position are one quantity, and `Seek` and `Get` must agree on it. That is
why record number 1 is byte 0 of the file
([**RD-VBAL §5.4.5.3** Seek Statement](rd-vbal.5.4.5.3.seek-statement.md)).

**The next record.** On a `Random` channel, a `Put` or a `Get` leaves the file-pointer-position at the start of the
next record, however much of its own record it wrote or read, as in MS-VBA (recorded in Excel). The next `Put` or
`Get` without a record number reads or writes that next record, and `Loc` is the number of the record just written or
read. Neither holds after a `Get` past the end of the file (below). After a `Get`, `EOF` is `True` when the file ends
inside the record read, even when the file holds all of the variable read.

**After a `Get` past the end of the file.** `Seek` and `Loc` count the whole record, or on a `Binary` channel every
byte asked for. The next `Get` or `Put` without a record number does not start that far, as in MS-VBA (recorded in
Excel):

- When the file ends inside what was read, it starts at the end of the file.
- When the `Get` began at or past the end of the file, it starts where that `Get` began.

A `Put` then moves a `Random` channel to the position `Seek` gives. A `Binary` channel stays behind it: each later
`Get` or `Put` without a record number goes on from where the last one ended. A record number or a `Seek` statement
sets the position directly.

## Implementation

|Name|Role|
|---|---|
|`RecordDataFormat`|Implements the `Put`/`Get` record format: **MS-VBAL §5.4.5.11**'s Variant type descriptors and binary widths.|
|[IFileChannel](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannel.html)|A file channel. Its record surface is the one `Put` and `Get` use.|
