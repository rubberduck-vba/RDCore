# 6.5 Visual Basic 6.0 Screen Object

> [!NOTE]
> This section is RD-VBAL's own. MS-VBAL has no section for the libraries of Visual Basic 6.0.

A Visual Basic 6.0 project names `Screen`, of the `VB` library's hidden `Global` module, without a reference to it. RD-VBA implements the object itself:
`Screen` is one object of the session, also named `VB.Screen` and `VB.Global.Screen`. An RD-VBA project that does not reference `VB` has no `Screen`.

## Members

|Member|Value|
|---|---|
|`Width`, `Height`|A `Single`: the primary screen's size in twips.|
|`TwipsPerPixelX`, `TwipsPerPixelY`|A `Single`: `15`.|
|`MousePointer`|An `Integer`, `0` until one is assigned. It keeps `0` to `15` and `99` until the session is composed again; any other value raises error `380` and changes nothing.|

A value assigned to `MousePointer` is converted to `Integer` first, so `"abc"` raises `13` and `32768` raises `6`.

## The size of the screen

RDForms reads the primary screen's whole area, the taskbar included, in pixels of 1/96 inch, rounded to whole pixels; a twip value is that times 15. It is
read each time the program asks, and needs no form. A form's `Left` and `Width` are in the same units, so `(Screen.Width - Me.Width) / 2` centres it.

|Where the program runs|`Width` and `Height`|
|---|---|
|A 1920 x 1080 screen at 100%|`28800` and `16200`.|
|A 1920 x 1080 screen at 150%|`19200` and `10800`.|
|With `--unattended`, or with headless windows|`28800` and `19200`: the headless screen is 1920 x 1280.|
|With no RDForms (a built program with no form, `Forms:VB` set to `Off`), or where its windows cannot be started|Error `429`.|

> [!NOTE]
> **Not implemented.** The pointer on the screen does not change with `MousePointer`. `ActiveForm`, `ActiveControl`, `FontCount`, `Fonts` and `MouseIcon`
> raise error `438`.

## Implementation

|Type or member|Role|
|---|---|
|`ScreenCallProvider`|Answers `Screen` and the members of its object.|
|`IFormHost.GetScreenSize`|Reads the primary screen's size, which RDForms does.|
