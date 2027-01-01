# VB6 projects
<sup>_Ce document est disponible en [français](vb6-projects.fr.html)_</sup>

RDCore works on a _workspace_: a folder with a project file, `.rdproj`, that names the project's modules, other files and references. A VBA project
gets one with `rdc new` (see [Bringing a VBA project over](getting-started.md#bringing-a-vba-project-over)). A Visual Basic 6 project gets one from its
`.vbp`.

---
## Importing a `.vbp`

```
rdc import <path>
```

`<path>` is the `.vbp`, or a folder that holds one. The `.rdproj` is written next to the `.vbp`, which is left as it is. The `.rdproj` records the
`.vbp` it was made of (`SourceProject`), which makes the workspace a VB6 one for an editor that does not name the language itself. `rdc run`, `rdc bench` and `rdc build` take the language from it too, whatever the setting says, and a program `rdc build` makes runs as VB6.

|From the `.vbp`|In the `.rdproj`|
|---|---|
|The project's name|The project's name.|
|Modules, classes and forms|Modules.|
|User controls, property pages, user documents, designers, related documents, the resource file|Files of the project, which are not compiled.|
|References|References to the libraries the platform has a description of, by GUID and version.|
|Conditional compilation arguments (`CondComp`)|The project's precompiler constants.|

What cannot be carried over is skipped, and the import says what and why:

- a reference to a library the platform has no description of (`rdc export-library` can describe one; see [The shell and the rdc commands](rdc.md#commands));
- a reference to another project;
- an ActiveX control: the platform hosts none;
- a file at an absolute path on another drive than the project's folder;
- a startup object other than `Sub Main`, such as a form, and the project's type;
- a `CondComp` line that VB6 itself refuses.

The complete rules are in [**RD-VBAL §2.2.3.5** Importing a VB6 Project](specs/rd-vbal.2.2.3.projectfile.md#2235-importing-a-vb6-project).

### Importing again

After a change to the project in the VB6 IDE, import the `.vbp` again: `rdc import --force <path>`. The `.vbp` replaces what the `.rdproj` says of the
name, the references, the files and the conditional compilation arguments. The `.rdproj` keeps the rest, such as its settings files. Without `--force`,
`rdc import` keeps an existing `.rdproj`.

### Wrong letters: a project in another code page

A project written on a Russian, Polish or Japanese computer can show wrong letters, in its forms and in its code, with no message. A file that VB6 saved
holds its text in the ANSI code page of the computer that wrote it. RDCore does not detect it: it reads the code page of the `Environment.AnsiCodePage`
setting, which is 1252 (Western European) unless you set another. Set the one of the project's computer:

```
rdc config Environment.AnsiCodePage 1251
```

In the shell, the command is `CONFIG Environment.AnsiCodePage 1251`. Common code pages are 1250 (Central European), 1251 (Cyrillic), 932 (Japanese) and
936 (Simplified Chinese).

The setting covers the module files that have no byte order mark and are not valid UTF-8, and the texts a VB6 form keeps in its `.frx`, such as a long
text, a list's items and a tooltip. It takes effect the next time the platform starts. A program that `rdc build` made keeps the code page it was built
with, so build it again.

---
## The language

The platform serves a workspace as VBA unless its client names another language. A client names VB6 as `vb6`
([**RD-VBAL §2.0.2.1.1** The language](specs/rd-vbal.2.0.2.client-server-capabilities.md#20211-the-language)).

Served as VB6, a project has two libraries it does not list as references, as in the VB6 IDE:

- `VBRUN`: the constants of every VB6 project (`vbTwips`, `vbHourglass`, `vbChecked`, `vbLeftButton`) and the `PropertyBag` class;
- `VB`: `Form`, its controls, and the `App`, `Screen`, `Printer`, `Clipboard` and `Forms` objects.

A form's controls are names of its module. A control of a control array is named with its index: `Command1(0)`.

A control array, of menu items or of other controls, has `Count`, `LBound` and `UBound`, and `For Each` goes through its elements in the order of their
indexes. Its elements share one handler of each event, which takes the index of the element first: `Private Sub mnuRecent_Click(Index As Integer)`. An
element's `Index` is its index in the array; a control of no array raises 343 for it.

`Load picCell(3)` adds the element of index 3, and `Unload picCell(3)` takes out an element the program loaded. A loaded control is a hidden copy of the
element of the lowest index; a loaded menu item goes among the others in the order of their indexes. They raise what VB6 raises: 360 for an element that is
loaded already, 341 for a negative index, 6 for one above 32767, 340 for an index no element has, 362 for an element of the form's file, and 361 for a menu
item that is in no array.

A ListBox's and a ComboBox's items are reached as in VB6, on a list of the form's file and on one that `Controls.Add` adds: `AddItem`, `RemoveItem`,
`Clear`, `List(Index)`, `ItemData(Index)`, `ListIndex`, `ListCount`, `NewIndex` and `Text`, and a ListBox's `Selected(Index)` and `SelCount`. They raise
what VB6 raises: 5 for an `AddItem` index outside 0 to `ListCount` and a `RemoveItem` one outside the items, 381 for an `ItemData` or `Selected` one
outside the items, 380 for a `ListIndex` outside -1 to `ListCount` - 1, and 383 for an assignment to `ListCount`, `NewIndex` or `SelCount`. `Column` is
an MSForms ListBox's, and raises 438. **RD-VBA addition:** `ItemIcon(Index)` is the picture drawn before an item, a `StdPicture` that is read, let and
`Set` as a `Picture` is. A picture `LoadPicture` gave the program reads back as the same object and follows its item through `AddItem` and `RemoveItem`;
an item with none reads `Nothing`. An index outside the items raises 381.

A control's `Font` is a `StdFont`, the same object on every read. A change through it changes every control that holds it, and
`Set Text2.Font = Text1.Font` shares the font. So does a `Set` of a font of the program's: after `Set Label1.Font = f`, `Label1.Font Is f` is
True, a change through either is seen through the other, and a control given another font stops following `f`. `Text1.Font = "Arial"` sets its
`Name`, its default member, and a `Set` to `Nothing` raises 380. `FontBold`, `FontItalic`, `FontName`, `FontSize`, `FontStrikethru` and
`FontUnderline` are the `Font`'s `Bold`, `Italic`, `Name`, `Size`, `Strikethrough` and `Underline`.

A picture set in the form's designer is a `StdPicture`, the same object on every read: `Set Image1.Picture = Image2.Picture` gives it to another control,
`SavePicture` writes it, and it stays usable after its control is given another picture or its form is unloaded. A picture property that holds none, such
as a `Picture` or a `MouseIcon`, reads an empty picture, whose `Type` and `Handle` are 0, and never `Nothing`, as in VB6. `PaintPicture` raises 481 for an
empty picture.

> [!NOTE]
> **Not implemented.** VB6's default icon: the `Icon` of a form whose designer sets none reads an empty picture.

An object assigned to a control's text, number or Boolean property gives the value of its default member, late bound as early bound: with `o` a control held
`As Object`, `o.Tag = Text2` stores the text of `Text2`. Late bound, `Nothing` and an object with no default member raise 13, and the property keeps its
value.

A form and a PictureBox draw with `Cls`, `Line`, `Circle`, `PSet`, `Point`, `PaintPicture`, `Scale`, `CurrentX` and `CurrentY`, in their own scale.
`PaintPicture` draws a picture of the program's, such as one `LoadPicture` gives, or another control's `Picture`. It raises what VB6 raises: 91 for
`Nothing`, and, given late bound, 13 for a value that is not an object and 481 for an object that is not a picture.

A form's `Left`, `Top`, `Width` and `Height` are its whole window's, in twips, with its title bar, borders and menu bar, and setting one moves or sizes
the window; `ScaleWidth` and `ScaleHeight` are the inside. A form whose `StartUpPosition` is Manual opens where its file says. On Linux, the window
manager has the last word on where a window goes.

A form's `WindowState` is read and set with `vbNormal`, `vbMinimized` and `vbMaximized`, and moving or sizing a minimized or maximized form raises
384, as in VB6.

A control's `Container` is the form, Frame or PictureBox that holds it. `Set Command1.Container = Frame1` moves the control, with what it holds, into
another container of the same form. It keeps its place in pixels, and its `Left` and `Top` read in the new container's scale. `Nothing`, a control that
holds no others (a TextBox), the control itself, a control it holds, and another form or its controls raise 425. A Timer has no `Container` (438),
and an assignment without `Set` raises 438.

### The unit of `Screen`

`Screen.Width` and `Screen.Height` are in twips in a VB6 project, and `Screen.TwipsPerPixelX` is 15. They are in pixels in an RD-VBA project, where
`TwipsPerPixelX` is 1.

A VB6 project with forms ported to RDForms may have them in pixels too, as those forms' own `Left` and `Width` are. To choose it, port the project with
`rdc port --unit pixels` ([Porting a form to RDForms](rdc.md#porting-a-form-to-rdforms)), which writes this in the `ProjectInfo` of the `.rdproj`:

```json
"ScreenUnit": "Pixels"
```

Without it, or with `"Twips"`, the project stays in twips. A program of several projects has the unit of the project you run.

With that choice, `Screen` is in pixels for the whole project, and a VB6 form that is not ported stays in twips: `(Screen.Width - Me.Width) / 2` is then wrong in that form. The
port has a warning for each such line.

Changing `ScreenUnit` by hand in a project whose forms are ported changes no code. Going from twips to pixels, rewrite the lines that read `Screen`:

|Code|Rewritten|
|---|---|
|`Me.Left = (VB.Screen.Width - CSng(Me.Width * 15)) / 30`|`Me.Left = (Screen.Width - Me.Width) / 2`|
|`VB.Screen.Width` or `VB.Screen.Height`, in any other line|`(VB.Screen.Width / VB.Screen.TwipsPerPixelX * 15)`, which is in twips in either unit|
|`VB.Screen.TwipsPerPixelX` that the code reads before these changes|`15`|

An RD-VBA project whose code reads `VB.Screen` in twips needs the same changes.

> [!NOTE]
> **Not implemented.**
> - A form or a PictureBox that is not shown draws nothing, and its `Point` reads -1, whatever its `AutoRedraw`. VB6 draws on one whose `AutoRedraw`
>   is True.
---
## Running a VB6 project

The import makes `Startup="Sub Main"` the project's entry point (`"entryPoint": "Main"`), unless the `.rdproj` already names one. Another startup
object, such as a form, is not carried over. `rdc run` and `rdc build` start the program at the `Sub Main` of its one standard module that declares
one, or at the procedure the `.rdproj` names in its `build` section:

```json
"build": { "entryPoint": "Module1.Main" }
```

See [Running a program](rdc.md#running-a-program).

---
[ACCUEIL](index.fr.md) • [HOME](index.md) | ℹ️ [BIENVENUE](introduction.fr.md) • [WELCOME](introduction.html) | 🧩 [BÂTISSONS](getting-started.fr.md) • [BUILD](getting-started.html) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
