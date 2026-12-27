# 6.5 Screen Object

> [!NOTE]
> This section is RD-VBAL's own. MS-VBAL has no section for the libraries of forms.

`Screen` is the primary screen. The `VB` library has one, in twips, and RDForms has one, in pixels. RD-VBA implements both objects itself. Each is one object
of the session, and its class is the `Screen` of its library.

|Object|Also written|`Width` and `Height`|
|---|---|---|
|`VB.Screen`, of the hidden `Global` module|`VB.Global.Screen`|A `Single`, in twips.|
|`RDForms.Screen`, of the `Globals` module|`RDForms.Globals.Screen`|A `Double`, in pixels of 1/96 inch.|

## What the name means

|`Screen`, alone, in|Means|
|---|---|
|The code of an RDForms form|`RDForms.Screen`: the lengths of the form are in pixels too.|
|Another module of a Visual Basic 6.0 project, or a form that is not ported|`VB.Screen`, with an RDForms form in the project or without.|
|Another module of an RD-VBA project that has RDForms, by a reference or because it has an RDForms form|`RDForms.Screen`, unless the project references `VB` before RDForms.|
|A project that has neither RDForms nor `VB`|Nothing.|

The name of the class, as in `Dim s As Screen`, means the same library's. A declaration of the project named `Screen` comes before both, as for any other name
([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)).

A form's own `Left` and `Width` are in the unit of the `Screen` its code names, so `(Screen.Width - Me.Width) / 2` centres a form of either kind from its own
code. A standard module of a Visual Basic 6.0 project that places an RDForms form writes `RDForms.Screen`. `rdc port` writes `VB.Screen` in the code of the
form it ports, which goes on reading twips.

## Members

|Member|Value|
|---|---|
|`Width`, `Height`|The primary screen's size, in the unit of the object.|
|`TwipsPerPixelX`, `TwipsPerPixelY`|A `Single`: `15` in `VB.Screen` and `1` in `RDForms.Screen`, so `Screen.Width / Screen.TwipsPerPixelX` is a number of pixels in both.|
|`MousePointer`|An `Integer`, `0` until one is assigned. The two objects have one pointer. It keeps `0` to `15` and `99` until the session is composed again; any other value raises error `380` and changes nothing.|

A value assigned to `MousePointer` is converted to `Integer` first, so `"abc"` raises `13` and `32768` raises `6`.

## The size of the screen

RDForms reads the primary screen's whole area, the taskbar included, in pixels of 1/96 inch, rounded to whole pixels; a twip value is that times 15. It is
read each time the program asks, and needs no form.

|Where the program runs|`VB.Screen`|`RDForms.Screen`|
|---|---|---|
|A 1920 x 1080 screen at 100%|`28800` and `16200`.|`1920` and `1080`.|
|A 1920 x 1080 screen at 150%|`19200` and `10800`.|`1280` and `720`.|
|With `--unattended`, or with headless windows, whose screen is 1920 x 1280|`28800` and `19200`.|`1920` and `1280`.|
|With no RDForms (a built program with no form, `Forms:VB` set to `Off`), or where its windows cannot be started|Error `429`.|Error `429`.|

> [!NOTE]
> **Not implemented.** The pointer on the screen does not change with `MousePointer`. `ActiveForm`, `ActiveControl`, `FontCount`, `Fonts` and `MouseIcon`
> of `VB.Screen` raise error `438`. `RDForms.Screen` does not have them.

## Implementation

|Type or member|Role|
|---|---|
|`ScreenCallProvider`|Answers `VB.Screen` and `RDForms.Screen`, and the members of each.|
|`ReferencePrecedence`, `ScopeTreeSymbolResolver`|Say what the name means, in the editor and in the run.|
|`IFormHost.GetScreenSize`|Reads the primary screen's size, which RDForms does.|
