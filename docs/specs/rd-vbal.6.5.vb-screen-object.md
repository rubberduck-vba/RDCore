# 6.5 Screen Object

> [!NOTE]
> This section is RD-VBAL's own. MS-VBAL has no section for the libraries of forms.

`Screen` is the primary screen. The `VB` library has one, in the unit of the project ([below](#the-unit-of-the-project)), and RDForms has one, in pixels. RD-VBA implements both objects itself. Each is one object
of the session, and its class is the `Screen` of its library.

|Object|Also written|`Width` and `Height`|
|---|---|---|
|`VB.Screen`, of the hidden `Global` module|`VB.Global.Screen`|A `Single`, in the unit of the project.|
|`RDForms.Screen`, of the `Globals` module|`RDForms.Globals.Screen`|A `Double`, in pixels of 1/96 inch.|

## The unit of the project

|The project that is run|`VB.Screen` is in|
|---|---|
|An RD-VBA project|Pixels.|
|A Visual Basic 6.0 project with no RDForms form|Twips.|
|A Visual Basic 6.0 project with an RDForms form (`.rdform`)|What its project file says in `ScreenUnit` ([§2.2.3.1](rd-vbal.2.2.3.projectfile.md#2231-rdcoreproject)). Twips when it says nothing.|

A `ScreenUnit` in a project that has no choice is ignored. The code of a referenced project reads the screen in the unit of the project that is run. A debug
session, a test session and a built program have the same unit as `rdc run`.

## What the name means

|`Screen`, alone, in|Means|
|---|---|
|The code of an RDForms form|`RDForms.Screen`: the lengths of the form are in pixels too.|
|Another module of a Visual Basic 6.0 project, or a form that is not ported|`VB.Screen`, with an RDForms form in the project or without.|
|Another module of an RD-VBA project that has RDForms, by a reference or because it has an RDForms form|`RDForms.Screen`, unless the project references `VB` before RDForms.|
|A project that has neither RDForms nor `VB`|Nothing.|

The name of the class, as in `Dim s As Screen`, means the same library's. A declaration of the project named `Screen` comes before both, as for any other name
([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md)).

`(Screen.Width - Me.Width) / 2` centres an RDForms form from its own code, as both are in pixels. It centres a VB6 form, whose `Width` is in twips, in a
project whose `VB.Screen` is in twips. A standard module that places an RDForms form writes `RDForms.Screen` in a project whose `VB.Screen` is in twips. `rdc port` writes the code of the form
it ports for the project's unit: in twips, it writes `VB.Screen`.

## Members

|Member|Value|
|---|---|
|`Width`, `Height`|The primary screen's size, in the unit of the object.|
|`TwipsPerPixelX`, `TwipsPerPixelY`|A `Single`: `15` where `VB.Screen` is in twips, `1` where it is in pixels and in `RDForms.Screen`. `Screen.Width / Screen.TwipsPerPixelX` is a number of pixels in all three.|
|`MousePointer`|An `Integer`, `0` until one is assigned. The two objects have one pointer. It keeps `0` to `15` and `99` until the session is composed again; any other value raises error `380` and changes nothing.|

A value assigned to `MousePointer` is converted to `Integer` first, so `"abc"` raises `13` and `32768` raises `6`.

## The size of the screen

RDForms reads the primary screen's whole area, the taskbar included, in pixels of 1/96 inch, rounded to whole pixels; a twip value is that times 15. It is
read each time the program asks, and needs no form.

|Where the program runs|In twips|In pixels|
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
|`RDCoreProject.ScreenUnitIn`, `SessionScreen`|The unit of a project, and of the session it is composed in.|
|`ReferencePrecedence`, `ScopeTreeSymbolResolver`|Say what the name means, in the editor and in the run.|
|`IFormHost.GetScreenSize`|Reads the primary screen's size, which RDForms does.|
