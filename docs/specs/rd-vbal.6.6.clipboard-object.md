# 6.6 RDForms Clipboard Object

> [!NOTE]
> This section is RD-VBAL's own. MS-VBAL has no section for the libraries of forms.

`Clipboard` is the system's clipboard, whose text a program reads and writes on Windows, macOS and Linux. A project has the name when it has an RDForms form
or a reference to `RDForms`, whose property `RDForms.Globals.Clipboard` it is. It is one object of the session, and its class is `RDForms.DataObject`.

A Visual Basic 6.0 project names the `Clipboard` of its `VB` library, with an RDForms form or without: its class is `VB.Clipboard`, and it is the same
clipboard. `RDForms.Clipboard` names RDForms' object there.

## Members

|Member|Effect|
|---|---|
|`SetText Text, [Format]`|Puts the text on the clipboard, in place of all it holds. The text ends at its first `Chr$(0)`.|
|`GetText([Format])`|A `String`: the text, or `""` when the clipboard holds none.|
|`GetFormat(Format)`|A `Boolean`: whether the clipboard holds that kind of data. An empty text is a text.|
|`Clear`|Empties the clipboard.|

Text is Unicode, and its line ends are kept as they are: text copied from a Linux program often has `vbLf` alone.

`Format` is a number, converted to `Integer` first: `32768` raises `6`, and `Null` raises `94`.

|`Format`|`GetText`, `SetText`|`GetFormat`|
|---|---|---|
|`1`|The text, as with no format.|Whether there is a text.|
|`2`, `8`, `15`: a bitmap, a device-independent bitmap, files|Error `460` ([VBR00460](../diagnostics/vbr00460.md)). `SetText` changes nothing.|Error `438`: not implemented.|
|Another number|Error `460`.|`False`.|
|A `String`, the name of a kind of data of the program's own|Error `438`: not implemented.|Error `438`: not implemented.|

Visual Basic 6.0's `Clipboard` takes a format as Visual Basic 6.0 does. A `String` that is a number is that number, and any other raises `13`. `Null` raises
`13` in `GetText` and `SetText`, and `94` in `GetFormat`.

> [!NOTE]
> **Not implemented.** `PutInClipboard`, `GetFromClipboard` and `StartDrag` raise error `438`. So do `GetData` and `SetData` of Visual Basic 6.0's
> `Clipboard`, and its formats `vbCFRTF` and `vbCFLink`.

## Where the clipboard is

RDForms reads and writes the clipboard, with or without a form.

|Where the program runs|The clipboard|
|---|---|
|On a desktop|The system's.|
|With `--unattended`, or with headless windows|One in memory. The person's clipboard is neither read nor changed.|
|With no RDForms (a built program with no form, `Forms:VB` set to `Off`), or where its windows cannot be started|Error `429`.|

Once the program has ended, Windows keeps the text. On Linux, the text stays only if the desktop has a clipboard manager that keeps it.

The `Clipboard` category of the [execution policy](rd-vbal.2.6.3.runtime-errors.md#run-time-errors-raised-by-the-execution-policy) decides whether a program
may use it: every member raises error `70` where the category is `Block`, and a module that names `Clipboard` does not load where it is `Halt`.

## Waiting for another program

A call returns once the clipboard has answered, and waits two seconds at most. Error `521` ([VBR00521](../diagnostics/vbr00521.md)) says that another
program holds the clipboard, or did not answer in time. The program can wait and try again.

On Linux, the answer comes with the windows' other messages. A form's events that the user causes during the wait are raised after the call, in their order.
What their handlers assign to an argument, such as `KeyAscii` or `Cancel`, then has no effect.

## Implementation

|Type or member|Role|
|---|---|
|`ClipboardCallProvider`|Answers `Clipboard`, RDForms' and Visual Basic 6.0's, and the members of each object.|
|`IFormHost.ClipboardHasText`, `GetClipboardText`, `SetClipboardText`|Read and write the clipboard, which RDForms does.|
