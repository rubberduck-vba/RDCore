# The shell and the rdc commands
<sup>_Ce document est disponible en [français](rdc.fr.html)_</sup>

`rdc.exe`, at the root of the platform beside `rdcore.json`, is RDCore's command-line program. Started alone, it opens the RD-VBA shell. Given a command, it
runs that command and exits.

|Command line|What it does|
|---|---|
|`rdc`|Opens the shell on a scratch workspace of its own, deleted when the shell exits.|
|`rdc --workspace <path>`|Opens the shell on a workspace (see [Bringing a VBA project over](getting-started.md#bringing-a-vba-project-over)).|
|`rdc <command> [<options>]`|Runs a command (below), without the shell.|
|`rdc --help`|Lists the options `rdc` itself takes.|
|`rdc <command> --help`|Lists the options of that command.|

A command `rdc` does not know is answered with the list of the commands it knows.

---
## The shell

The shell runs what you type. A line with no line number runs right away: `Debug.Print 6 * 7`. A line that starts with a line number is written into
the _current program_: `10 Debug.Print "Hello"`. The current program is the body of an implicit procedure named `Main`, in an implicit module named
`Program`. It stays in memory until `NEW`, `LOAD` or `EXIT`.

A numbered line in a block the program has no closer for (an `If`, a `Select Case`, a loop, a `With`) starts _block completion_. The next line
opens on the number plus 10, selected, and the closers the block needs are shown faint under it, with their numbers: after `120 If x > 0 Then`, the
line is `130` and `140 End If` is under it. Tab takes the number, and a number you type replaces it. Once the block has a statement, the closer is
offered after the number, and Tab takes it and enters the line. Each line is written into the program as you enter it. Block completion ends at the
last closer, an empty line, a command, or a line with no number. It never renumbers a line: when the program's next line leaves no number for a
closer, the shell says so.

On a workspace (`rdc --workspace <path>`), the shell runs each line in the workspace's project: `Main`, `Program.Main` and the other public procedures
of the project can be called from the prompt. There is no current program. A numbered line, and the commands that work on the program (`LIST`,
`FOLD`, `NEW`, `SAVE`, `LOAD`, `RUN`, `ANALYZE`, `DUCKY`, and `CONT` to a line), answer `NO PROGRAM ERROR`.

On a workspace, `BREAK` takes a module and a line of its file: `BREAK Other 9`, `BREAK Other 9 I > 5`, `BREAK TOGGLE Other 9`. `BREAK` alone lists them
as `Other 9`, and `BREAK CLEAR` removes them all. A module the workspace does not have answers `UNDEF'D MODULE ERROR`, and a line no statement begins on
answers `NO STATEMENT AT Other 9`.

The shell's language is RDCore BASIC: a variable one line assigns is the one the next line reads, without a `Dim`, and `Print` alone is a statement.

|Command|What it does|
|---|---|
|`HELP`|Lists the shell commands.|
|`LIST`|Shows the program, formatted, or a range of its lines: `LIST 100-200`.|
|`FOLD <line#>`|Folds the block that starts at a line (an `If`, a `Select Case`, a loop, a `With`) in a listing, or unfolds it.|
|`INLAYS ON`, `INLAYS OFF`|Shows the language server's hints in a listing (the parameter each argument is given to, the type of a declaration that states none), or hides them.|
|`NEW`|Clears the program.|
|`SAVE [<name>]`, `LOAD <name>`|Writes the program to a `.rdc` text file, or reads it from one. `SAVE` alone writes to the file the program came from.|
|`RUN`|Runs the program.|
|`ANALYZE`|Analyzes the program and reports its [diagnostics](diagnostics/index.md).|
|`BREAK <line#> [<condition>]`|Sets or clears a breakpoint at a line; with a condition, it waits on it: `BREAK 40 I > 5`. `BREAK TOGGLE <line#>` turns one off or on again, `BREAK` alone lists them, and `BREAK CLEAR` removes them all.|
|`CONT [<line#>]`|Goes on from a stop, or from a line: `CONT 200`.|
|`STEP`, `STEP INTO`, `STEP OUT`|Runs one statement of the stopped program: over calls, into them, or to the end of the current procedure.|
|`STACK`|Shows the procedures the stopped program is in, innermost first.|
|`VARS [<n>]`, `FRAME <n>`|Shows the variables of the stopped program. `VARS 1`, or `FRAME 1` then `VARS`, is about the procedure that called.|
|`EDITS`|Shows the edits made at a stop that are not applied to the program, and why (see [Edit and Continue](edit-and-continue.md)).|
|`DUCKY [<line#>]`|Proposes what can be done about the program, or one of its lines, and does what you choose.|
|`CONFIG`|Shows your settings and sets them, with completion. Formatting changes apply right away.|
|`THEME LIST`, `THEME <name>`|Lists the shell's color themes, or picks one.|
|`CLEAR`|Clears the console.|
|`MEMORY`, `PEEK <address>`, `POKE <address>, <byte>`|Shows a summary of the session's memory, reads a byte of it, or writes one.|
|`EXIT`|Ends the session and exits. `BYE` and `QUIT` do the same.|

`Ctrl+C` stops a running program. At a stop (a `Stop` statement, a failed `Debug.Assert`, a breakpoint or `Ctrl+C`) the shell lists the two lines above
the stopped line and the two below it, with the stopped line highlighted, then says `BREAK IN` and the line number. A run-time error that nothing
handles stops the program at the statement that raised it, as in the VBIDE: the shell lists the lines around that statement the same way, then shows
the error. `CONT` runs the statement again, and `END` ends the program as an `End` statement does: the variables that earlier lines assigned, the
`Static` locals, the objects and the open files go with it, and no `Class_Terminate` runs. An error that an `On Error` statement handles does not stop it. A step lists
nothing: it says only `BREAK IN` and the line number, or shows the error it stopped at. `CONFIG CLI.BreakListingLines`
sets how many lines are listed on each side, from the next start of the shell; `0` lists none. At a stop you can type statements as in the VBIDE's
immediate pane, and edit the program before you go on.

Ending a program that waits for a call to a `Declare`d procedure or to an automation server's object ends that call half a second later, if it has not
returned: when a debugger ends the program (Stop in VS Code). The program is stopped with no error, and none of its error handlers
runs. The process that makes the calls is stopped with the call, and the next call starts another. Every object that process held is lost: a variable of
another session that holds one gets error 462 at its next use. A call another session has in progress fails at once, with error 462, or 49 for a
`Declare`d procedure. An application the program started with `CreateObject` that runs in its own process, such
as Excel, is left running, and may stay open with no window.

A call that an event handler makes is ended the same way, also while the program waits at a stop, or for its forms once its own code is over. So is one in
progress when another handler ends the program, with an `End` statement or with an error it doesn't handle itself. The program is over once its
handlers are.

A call that is only waiting for another session's call to be over is abandoned, and the process keeps running: it still makes the abandoned call in its turn.
Some calls are not ended, and the program stops once they return:

- A call that acts on a form's window. A modal form is hidden, which ends its `Show`.
- A call to a `Declare`d procedure of a [trusted library](specs/rd-vbal.2.3.4.external-host.md#trusted-libraries) that runs in process.
- A call that shows a `CommonDialog`'s dialog, when the form is in the program's own process. Only the user closes the dialog.
- A call made by a watch, or by a statement typed at a stop.
- A call made by a test run that is cancelled.

If the program is not over 5 seconds after Stop, VS Code says that it is still stopping, and the debug session ends when the program does. With no debugger,
when a handler has ended the program and a call has not returned 5 seconds later, `rdc run` and a built program say so and exit with code 1.

`Ctrl+C` in the shell is a break and ends no call either.

A line typed at the prompt runs under the debugger as `RUN` does: a `Stop`, a breakpoint or an error in the code it calls stops it there, and `STACK`
shows the line's own procedure under the one that stopped. A stop in a module of a workspace lists the module's lines around it as `LIST` lists the
program, then says `BREAK IN`, the module and its line. A stop at an error in a module of a workspace lists the module's lines the same way, then shows the error with the module and its line.

> [!NOTE]
> The shell is a way to try the platform. Its current program is a single procedure: a project with more procedures runs in the shell on a workspace.
> The shell does not handle BASIC-style line numbers in your own modules.

---
## Commands

Each command takes a workspace as a folder, with or without a `.rdproj`, or as a single module file. A `.rdproj` or a `.vbp` given as the path names
its folder, and the command takes that folder's workspace. Without a path, it works on the current folder. A folder without a `.rdproj` is read as an
editor reads it: every module file under it, at any depth, is a module, and a single `.vbp` in it makes it a VB6 project (see
[**RD-VBAL §2.2.3**](specs/rd-vbal.2.2.3.projectfile.md)). `rdc run`, `rdc build`, `rdc bench` and `rdc compose` take the folder of a `.rdworkspace`
that has no `.rdproj` of its own as the workspace's primary project, the first folder the `.rdworkspace` loads, with the projects that project references.
The other projects of the workspace are not loaded. A `.rdworkspace` that loads none of its folders is refused, with the reason for each one.

|Command|Alias|What it does|
|---|---|---|
|`rdc new <path>`|`n`|Makes a workspace of a folder: writes a `.rdproj` that names each module file the folder holds, and references MSForms when it holds a UserForm. It also creates the `assets` folder, for the files the project's forms name, such as pictures. `--name` sets the project's name (the folder's by default), `--empty` writes a project with no files, and `--force` replaces an existing `.rdproj`.|
|`rdc import <path>`|`i`|Makes the `.rdproj` of a VB6 project, next to its `.vbp` (see [VB6 projects](vb6-projects.md)). `--force` replaces an existing `.rdproj`.|
|`rdc port <path>`|`p`|Ports a VB6 form or a UserForm to RDForms: a form, or each form of the project in a folder (below).|
|`rdc run [<options>] [<path>] [<arguments>]`|`r`|Runs the workspace's program (below). What follows the path is the program's command line, which `Command$` returns.|
|`rdc build [<path>]`|`bd`|Builds the workspace into a program: its executable, and the runtime it runs on (below).|
|`rdc compose [<path>]`|`co`|Composes the workspace for a host that runs it with no parser: writes `bin/<configuration>/<project>.rdcomposition`, or the file `--output` names, with the descriptions of the libraries its project references in `Symbols` beside it. The host reads the live lines of each module: the project's constants and the module's own `#Const` choose the branches of each `#If` when the program is composed. The composition names the libraries of extensions the project references, whose code the host gives (see [RDCore.Runtime.Hosting](https://github.com/rubberduck-vba/RDCore/blob/main/RDCore.Runtime.Hosting/README.md)).|
|`rdc config`|`configure`|Shows the platform's settings and sets them, as the shell's `CONFIG` does, without starting the platform.|
|`rdc export-library <library>`|`xl`|Describes a type library of this machine (a file such as `scrrun.dll`, its identifier, or its name) as a file a project can reference by name. `--dependencies` describes the libraries it depends on too.|
|`rdc compilation [<path>]`|`cc`|Says, for each procedure, whether it runs compiled, what keeps it in the interpreter, and what the interpreter runs for it when it is compiled.|
|`rdc bench [<path>]`|`b`|Times a workspace: its parse, its load, its analysis, then each `Public Sub Bench*()` of its standard modules, run by the configured execution engine, with what each case allocates.|
|`rdc bench-msvba`|`bm`|Writes the MS-VBA reference figures of the benchmark (`msvba.json`, or the file `--out` names). It runs the built-in corpus, the Excel automation cases and the Declare cases in MS-VBA, in a hidden Excel, and in RD-VBA, each in alternated rounds of its own on this machine (`--rounds`, 5; `--excel-rounds`, 3, for the Excel automation cases), runs each case `--runs` times a round (7; `--excel-runs`, 5, for an Excel automation case), and keeps the fastest run of each case on each side. `--only corpus,excel,declare` runs only the sections named and rewrites them in the existing file. It needs Windows, Excel, and Excel's "Trust access to the VBA project object model" setting; the Declare cases need 64-bit Excel. Their section is skipped, with a warning, and the file keeps its figures, when the execution policy does not let their library be called in process ([Declare calls](benchmarks/declare-calls.md#trusted-in-process); [Measuring MS-VBA](benchmarks/index.md#measuring-ms-vba)).|
|`rdc describe-ext <extension>`|`x`|Writes the manifest of a platform extension (see [Building on RDCore](building-on-rdcore.md)). `--rid` records the runtime identifier the extension was published for, such as `win-x64`. When the platform cannot load the extension's RDCore.SDK version (missing, or another minor version before 1.0, another major from 1.0), it writes no manifest and exits 1.|
|`rdc install`||Installs the platform `rdc` runs from for your user account, and puts `rdc` on your PATH (below). It takes no workspace.|
|`rdc install <package>`||Installs an extension package, the `.zip` an extension's release attaches, into the platform `rdc` runs from (below).|
|`rdc uninstall <title>`||Removes an installed extension from the platform `rdc` runs from. The extension the platform bundles is not removed.|
|`rdc extensions`||Lists the extensions of the platform `rdc` runs from, each with its version and the RDCore.SDK it was built on, and whether the platform loads it.|
|`rdc publish-ext <project> --title <Title>`||Publishes an extension's host project for one system and packs it into the package `rdc install` takes (below). It needs a .NET SDK on the machine.|
|`rdc login`||For the extension marketplace to come: signs you in through your browser (below).|
|`rdc logout`||For the extension marketplace to come: signs you out on this machine.|
|`rdc splash`|`s`|Writes the platform's splash as plain text, whether its output is a console or not. It takes no workspace.|

On a console, a command starts with the platform's splash. Output redirected to a file or a pipe has none, so it holds only what the command writes.

A verb that an extension of the platform declares (its manifest's `Verbs`, with the `CliCommand` capability) is a command of `rdc` too, listed beside
these. `rdc <verb> <workspace> [arguments]`, or `rdc <verb> [arguments]` in the workspace's folder for a verb whose workspace is the current folder,
brings the platform up with that workspace loaded, has the extension run the verb, and writes what the verb writes as it comes. `rdc` then tears the
platform down and ends with the verb's exit code. A command line that names no workspace folder where the verb needs one, or a folder that does not
exist, is refused with exit code 2 before the platform starts. A verb of `rdc`'s own of the same name is the one that runs.

`rdc` runs on the platform of its own folder, which holds `rdcore.json`. With any command, `--platform-root <path>` names another platform root.

### Running a program

`rdc run` runs the program's entry point:

- the procedure the `.rdproj` names as its entry point in its `build` section, `Module.Procedure` or `Procedure`: `"build": { "entryPoint": "Module1.Main" }`. A script is named by its module's name (`"entryPoint": "Backup"`) or as `Module.(Script)` (`"entryPoint": "Backup.(Script)"`), which also tells it from a procedure of that name, and the program starts at that script;
- otherwise, the script of the one standard module that is a script;
- otherwise, the `Sub Main` of the one standard module that declares one.

Given a module file that the `.rdproj` of its folder lists, `rdc run` runs that project from the file's module: from its script, or else from its `Sub Main`. The entry point the `build` section names does not apply, and the rest of the project does. A module file that no `.rdproj` of its folder lists is a project of its own.

A project with no entry point ([RDC30001](diagnostics/rdc30001.md)), or with more than one, such as a `Sub Main` in two standard modules or two scripts ([RDC30002](diagnostics/rdc30002.md)), does not run. Neither does a library (`"build": { "outputType": "Library" }`),
nor a project with a module that does not load. `Debug.Print` writes to the standard output. In a console application (`"build": { "outputType": "ConsoleApplication" }`), a `MsgBox` or an `InputBox` is drawn in the console and answered there, as in the shell, on every operating system. In any other program, they are RDForms dialogs, shown over its forms, on every operating system. On Windows, the `CLI.NativeDialogs` setting shows them as Windows dialog boxes instead, in either kind of program; on any other operating system it changes nothing. A form opens a window of its own in either.

|Option|What it does|
|---|---|
|`-c`, `--configuration`|`Debug` (the default) or `Release`.|
|`--unattended`|Nobody answers a dialog: a `MsgBox`, an `InputBox` or a `CommonDialog`'s dialog fails the run. The program knows it: the switch is first in `Command$` and in the arguments of `Main`, as it is for a built program, unless the program's command line already has it.|

The options go before the path. Everything after the path is the program's command line, switches included: `rdc run --unattended .` runs
unattended, and `rdc run . --unattended` only gives `--unattended` to the program. A `--` right after the path is skipped. With no path, the
current folder runs, and `--` comes before the program's command line. Without a path or a `--`, nothing goes to the program, and an option
`rdc` does not know is an error.

```
rdc run . --seed 42
rdc run . -- --seed 42
rdc run -- --seed 42
```

`Ctrl+C` does not stop a program that `rdc run` runs.

The exit code says how the run went:

|Exit code|Meaning|
|---|---|
|`0`|The program ended: its entry point returned, it ran an `End`, or it ran a `Stop` in `Release`.|
|`1`|A run-time error ended it, or a `Stop` in `Debug` interrupted it, with no debugger to stop for. The standard error says which, with the error's number and description, and under them what else the error says, such as the form a run nobody attends left loaded.|
|`2`|It could not start: no entry point, a module that does not load, or a `platform-settings.json` that is refused ([**RD-VBAL §2.3.3** Configuration](specs/rd-vbal.2.3.3.configuration.md#a-platform-settings-file-that-cant-be-used)).|

### Building a program

`rdc build` compiles the workspace into a program that runs without RDCore's parser, and without the workspace's sources: the program runs from its own folder,
wherever it is. It needs the same entry point as `rdc run`.

|Option|What it does|
|---|---|
|`-o`, `--output`|The folder the program is written to; `bin/<configuration>/<runtime>/` in the workspace by default.|
|`-n`, `--name`|The program's name; the project's by default.|
|`-c`, `--configuration`|`Debug` (the default) or `Release`.|
|`-r`, `--runtime`|The platform the program is built for, such as `win-x64` or `linux-x64`; the one `rdc` runs on by default.|

The program shows its dialogs as `rdc run` does, and its exit code says how it ran, as `rdc run`'s does. Run with `--unattended` among its arguments, it fails at the first `MsgBox`, `InputBox`, `CommonDialog` dialog or form it shows. The switch stays in `Command$` and in the arguments of `Main`.

A built program calls the outside world (a `Declare`d procedure, an automation server's object) as `rdc run` does, through a second process: its own
executable, started again as its external host, which ends with it.

A built program runs under the stricter of two execution policies: the one the platform gave it when it was built, and the one the
`platform-settings.json` file in its own folder gives where it runs ([**RD-VBAL §2.3.3** Configuration](specs/rd-vbal.2.3.3.configuration.md)).
Neither loosens the other: a call whose category either one sets to `Block` raises run-time error 70, and one whose category either sets to `Halt`
stops the program with `VBR50003`. That file's `AllowDllImports` and `AllowAutomation` switches, when `false`, block their category in the same way.
Without that file, the program runs under the policy it was built with. With one that is refused, it does not run: it writes what is wrong to its error
output, and its exit code is 2.
The rules that file gives for libraries, entry points and classes apply as the platform's own do; the program writes what is wrong with one to its error
output when it starts ([**RD-VBAL §2.6.3** Runtime Errors](specs/rd-vbal.2.6.3.runtime-errors.md#rules-for-libraries-entry-points-and-classes)).

`rdc build` and `rdc compose` name what they write after the project, and refuse a project whose name cannot be a file's: one with a character such as
`\` or `/`, or a name that Windows reserves, such as `NUL`. Change the name in the project file, name the program with `--name` (`rdc build`), or name
the file with `--output` (`rdc compose`). Without `--output`, both also refuse to write when the project's output folder, or something in it, leads to
another machine.

The executable is made of the .NET application host for the program's runtime. `rdc` comes with the hosts for `win-x64`, `win-arm64`, `linux-x64`,
`osx-x64` and `osx-arm64`, the runtimes the platform is published for, so it builds a program for any of them wherever it runs. For another runtime, it
uses the host in an installed .NET SDK. Where neither has it, the program is built without an executable; run with `dotnet <name>.dll`, it makes no call
to the outside world.

The executable of a program built for macOS (`osx-x64`, `osx-arm64`) is signed ad hoc, as the .NET SDK signs an application's: a Mac with Apple silicon
runs no executable that is not signed. The signature has no certificate: it is not a Developer ID signature.

An RDForms form in the format 2026.1 can name a picture by the path of a file, relative to its project's folder and inside it
(`Icon="assets/app.ico"`). `rdc run` reads the file when it makes the form, and makes the form without a picture it cannot read. A built program
carries these pictures, and `rdc build` and `rdc compose` refuse a project where one cannot be read.

The program's folder holds, in `Symbols`, a description of each library its project references, and of each library those depend on. The program
reads them from there, wherever the folder is.

When the project references a library that an extension of the platform provides, the folder also holds, in `Extensions`, that extension's folder as
the platform has it: its manifest and the files the manifest lists. The program loads the library from there, as the platform does, and loads no other
extension. A program whose folder does not hold it does not run, and its error names the library. Building it again into a folder that held an
extension the program does not reference removes it.

When the project has a Visual Basic 6.0 form, the folder also holds RDForms, which shows the program's forms, and the native libraries RDForms draws
with for the program's runtime. A program with no such form is built without them, and building it again into a folder that held them removes them.

The folder also holds the license terms of what the program runs on:

|File|Terms of|
|---|---|
|`NOTICE.md`, `LICENSE-GPLv3.md`|RDCore.|
|`LICENSE-MIT.md`|RDCore.SDK.|
|`THIRD-PARTY-NOTICES.txt`|The other packages in the folder, and the program's executable.|

Pass them on with the program. `NOTICE.md` says what they ask of you, and that your own code stays yours. `rdc` copies them from the platform it runs
from, and warns when it has none to copy.

### Porting a form to RDForms

`rdc port Forms/Board.frm` ports one form. Given a folder, `rdc port` ports each `.frm` of the project in that folder, at any depth. The project is the one
of the nearest folder, from there up, that has a `.rdproj` or a `.vbp`.

|File|After the port|
|---|---|
|`Board.frm`|Renamed `Board.rdform`. It keeps the `Attribute` lines and the code, rewritten where RDForms needs it (below), and not the form's description above them.|
|`Board.xaml`|New, beside it: the form and its controls, with the pictures the `.frx` held.|
|`Board.frx`|Deleted when `Board.xaml` holds all the data that the form and its controls have in it, and no other form of the project uses it. Otherwise it stays, and a warning says whose data it still holds, or which form uses it. A `.frx` whose name is not the form's stays too.|
|`.rdproj`|Lists `Board.rdform` where it listed `Board.frm`, in each project of the workspace that lists the form. A project with no `.rdproj` is given one.|

A VB6 form or a UserForm that holds a control RDForms cannot show, such as an ActiveX control, a VB6 `OLE` control or a UserControl of your project, is not
ported, and the message names each such control with its class, but not the controls inside it, such as those on the tabs of an `SSTab`. For an ActiveX
control of a UserForm, that class is its class id.

A property RDForms does not have does not stop the port: it is kept in the `.xaml` as text. `rdc port` writes a message for each one, with its line in a VB6
form. It writes none for a property that changes nothing, such as `_ExtentX` (used only by Visual Basic's designer), a form's `LinkTopic` or a UserForm's
property left at its default value. What such a property has in the `.frx` is not in the `.xaml`, so the `.frx` stays.

The port writes places and sizes in whole pixels, each rounded on its own to the nearest one, a half down: buttons of one size stay one size, and no size above
0 becomes 0. So are the area that a form or a Frame scrolls, a tab's size, the widths of columns, the width of a ComboBox's list, and the ends of a Line where
they are in pixels. A scale, such as `ScaleWidth`, and a font's size in points stay as they are. A length that was between two pixels is then another one: a
UserForm's button 85 points wide is 113 pixels, which the code reads as 84.75 points, so a line that compares its width with 85 does not find them equal. What
the code computes is not rounded.

An RDForms form's classes are RDForms' own, some of their members have another name or other values, and its code reads positions and sizes in pixels, where
a VB6 form's reads twips and a UserForm's reads points. The port rewrites the code for all of these, in the form's module and in the others that use it, and
lists the lines it changed. In a VB6 form's code, where a pixel is 15 twips:

|Code|Rewritten|
|---|---|
|`cmdOK.Left = 120`|`cmdOK.Left = 8`|
|`cmdOK.Left = margin`|`cmdOK.Left = margin / 15`|
|`cmdOK.Width + 60`|`CSng(cmdOK.Width * 15) + 60`|
|`cmdOK.Move x, y`|`cmdOK.Move x / 15, y / 15`|
|`Dim box As VB.Label`|`Dim box As RDForms.Label`|
|`Controls.Add("VB.Label", "box")`|`Controls.Add("RDForms.Label", "box")`|
|`Text1.Text = "x"`|`Text1.Value = "x"`|
|`List1.ListIndex = 0`|`List1.SelectedIndex = 0`|
|`Check1.Value = vbChecked`|`Check1.Value = True`|
|`Image1.Stretch = True`|`Image1.PictureSizeMode = 1`|
|`Text1.Parent.Caption`|`Me.Caption`|
|`cmdOK.Default = True`|`Me.DefaultButtonName = "cmdOK"`|
|`If cmdOK.Cancel Then`|`If Me.CancelButtonName = "cmdOK" Then`|
|`Picture1.Align = vbAlignTop`|`Picture1.Dock = vbAlignTop`|
|`startX = X`, in `Text1_MouseDown`|`startX = X * 15`|
|`Me.Scale`|`Me.ScaleMode = 1`|

A value is rewritten where the code gives a member a number, True, False or a constant of the form's library. A line of a VB6 form that
reads such a member stays as it is, with a warning, and so does a line that gives one the value of a variable.

An RDForms form names its default and its cancel button, and no button has a `Default` or a `Cancel`. In a VB6 form and in a UserForm, the port writes the
form's name for the button where the code shows which button it is: one the designer declares, or a variable that is only ever given such buttons of the form.
`False` clears the name only where it is that button's:

|Code|Rewritten|
|---|---|
|`cmdOK.Default = False`|`Me.DefaultButtonName = IIf(Me.DefaultButtonName = "cmdOK", "", Me.DefaultButtonName)`|
|`cmd(i).Default = True`|`Me.DefaultButtonName = "cmd(" & i & ")"`|
|`Set b = cmdOK`, then `b.Default = True`|`Me.DefaultButtonName = b.Name`|

A ported VB6 form and its PictureBoxes keep their `ScaleMode`, twips where the file gives none. Drawing, the ends of a Line, and `X` and `Y` in the mouse
handlers of the form and of a PictureBox are in that scale, as in VB6, so that code stands. The mouse handlers of any other control get `X` and `Y` in
pixels from RDForms, and in twips from VB6. A Frame has no scale: the ends of a Line in one are in pixels in RDForms, and the port converts them.

#### The unit of `Screen`

The port writes the lines that read `Screen` for the project's unit ([VB6 projects](vb6-projects.md#the-unit-of-screen)). An RD-VBA project is in pixels. A VB6
project is in twips, unless its project file says pixels or you port it with `--unit pixels`, which writes that in the project file:

|Code of a VB6 form|In twips|In pixels|
|---|---|---|
|`Me.Left = (Screen.Width - Me.Width) / 2`|`Me.Left = (VB.Screen.Width - CSng(Me.Width * 15)) / 30`|As written.|
|`If Me.Width > Screen.Width Then`|`If CSng(Me.Width * 15) > VB.Screen.Width Then`|As written.|
|`cmdOK.Left = Text1.Left + Text1.Width + 120`|`cmdOK.Left = (CSng(Text1.Left * 15) + CSng(Text1.Width * 15) + 120) / 15`|`cmdOK.Left = Text1.Left + Text1.Width + 8`|
|`n = Screen.Width`|`n = VB.Screen.Width`|`n = CSng(Screen.Width * 15)`|

In pixels, a line whose lengths are all the form's, its controls' or the screen's needs no conversion. A variable keeps the twips it held before the port,
so a line that reads or sets one is converted in both units, and so is a line that reads the form's `ScaleWidth`, which stays in its scale.

The port that changes a VB6 project to pixels changes `Screen` for the whole project. Port all its VB6 forms at once, by giving `rdc port` the project's
folder. In a project that keeps some of them:

|Code|What the port does|
|---|---|
|A line of a module that reads `Screen`, such as `n = Screen.Width`|Rewrites it: `n = CSng(Screen.Width * 15)`.|
|A line of a form that is not ported, such as `Me.Left = (Screen.Width - Me.Width) / 2`|Leaves it, with a warning that says what to write: the form's lengths are still in twips. `Screen.Width / Screen.TwipsPerPixelX` is right in both units, and has no warning.|
|A line that uses `Screen` to place a form held in a variable, such as `f.Left = (Screen.Width - f.Width) / 2`|Leaves it, with a warning. It is right once every VB6 form is ported, and then it has no warning.|

A module that another project of the workspace lists too has one text for both. When the port that changes a project to pixels would rewrite it, and the other
project stays in twips, the port is refused and no file changes. Any other port rewrites the module. If the other project has forms of its own that are not
ported, and what the port writes does not suit them, a warning names the project and the module: give that project its own copy of the module, as it was before
the port.

A program has the `Screen` of the project that is run. When that project references another, whose code expects `Screen` in twips and gets pixels, or the
reverse, the lines about `Screen` there give another result. The port of either project then has one warning, which names the project that is run, the one it
references and the files of these lines. Port both in the same unit, and every form of them, as a VB6 form that is not ported expects twips. `Screen` in the
code of an RDForms form is in pixels in every project, unless it is written `VB.Screen`.

`--unit` is refused in an RD-VBA project for twips, and in a project that already has an RDForms form for the other unit.

#### Event handlers

An RDForms control raises `Changed` when its value changes, `SelectionChanged` when a list's selected item changes, and `Validate` and `Validated` as the
focus leaves it. The port moves the handlers of Change and Click, and a UserForm's BeforeUpdate, AfterUpdate, Enter and Exit, to the event RDForms raises in
their place. A handler that each raise of that event stands for is renamed, with each call of it in any module: `Text1_Change` becomes `Text1_Changed`.
Where only some raises stand for it, the port keeps the handler under its name with `_Legacy` added, which no RDForms event reaches, with each call of it, and
writes a handler of the RDForms event that calls it where they do:

```vb
Private Sub Combo1_Changed()
    If Combo1.SelectedIndex = -1 Then Combo1_Change_Legacy
End Sub
```

Two handlers that land on one event are both kept the same way, and called from one handler, in the order the form's library raised them: Change before Click,
and BeforeUpdate before Exit, which is not called once `Cancel` is True. A UserForm's `ByVal Cancel As MSForms.ReturnBoolean` becomes `Cancel As Boolean`. The
Click handler of a UserForm's ListBox whose `MultiSelect` is not 0 is kept the same way under its name with `_Legacy` added, and nothing calls it: MS-VBA never
raises it. The Click handler of a VB6 ListBox keeps its name, as RDForms raises Click for a ListBox as VB6 does.

The handlers of an RDForms form's own events start with `Form_`. The port renames a UserForm's handlers of the events that RDForms raises, but for the
`Scroll` one, with each call of them: `UserForm_Initialize` becomes `Form_Initialize`, and `UserForm_QueryClose` becomes `Form_QueryUnload`. The key, mouse and
`DblClick` handlers, of the form or of a control, get the parameters RDForms gives them, and `KeyCode.Value` becomes `KeyCode`. RDForms gives a UserForm's
mouse handler `X` and `Y` in pixels, of 0.75 points each, so the port multiplies them by `0.75!` where the code reads them. The `!` keeps them of type Single:

|Code of a UserForm|Rewritten|
|---|---|
|`UserForm_Click()`|`Form_Click()`|
|`UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean)`|`Form_DblClick(Cancel As Boolean)`|
|`TextBox1_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer)`|`TextBox1_KeyDown(KeyCode As Integer, Shift As Integer)`|
|`startX = X`|`startX = X * 0.75!`|
|`Label1.Left = Label1.Left + X - startX`|`Label1.Left = (CSng(Label1.Left * 0.75) + (X * 0.75!) - startX) / 0.75`|

A procedure that a handler passes `KeyCode`, `KeyAscii` or `Cancel` to is rewritten with it, in any module, where it declares the parameter as MSForms does. What it
sets still reaches the control:

|UserForm code|Rewritten|
|---|---|
|`Sub Digits(ByVal key As MSForms.ReturnInteger)`|`Sub Digits(key As Integer)`|
|`If key.Value < 48 Then key.Value = 0`|`If key < 48 Then key = 0`|
|`Event Pressed(ByVal key As MSForms.ReturnInteger)`|`Event Pressed(key As Integer)`|

A member of an interface is rewritten together with every procedure that implements it, and an event of a class together with its handlers. Each stays as it is,
with a warning, where one of them uses the parameter as an object or is given anything else. While another UserForm is not ported yet, only the procedures that
the handlers of the ported form alone call are rewritten: the port of the last form rewrites the others.

A key or double-click handler stays as it is, with a warning that has the header to write, where its code uses `KeyCode`, `KeyAscii` or `Cancel` as an object,
as in a `With` block, or passes it to a parameter that is not rewritten and is not a `ByVal` number, String, Boolean or Date. So does one that the code
calls and gives anything but such a parameter of another handler. A mouse handler stays as it is, with the same warning, where its code assigns `X` or `Y`, or
passes one to a parameter through which it may be assigned, and where it reads one and the code calls it with anything but the `X` or `Y` of another handler:
those calls give points. A mouse handler of a VB6 form's control stays for the same reasons. It compiles, and its warning gives the factor, 15.

`StartDrag X, Y` becomes `StartDrag X * 0.75!, Y * 0.75!` where each parameter is `ByVal`, or is a Single or a Variant that its procedure never writes to. The
port looks for writes in the procedures of the form and of standard modules, and in those of the same module that they pass the parameter on to. The handler
also stays where the procedure is a class module's and the parameter is not `ByVal`, where it passes the parameter on by reference outside its module, and where the
port cannot analyze all of it, as when it uses a name that the project does not resolve.

A handler of an event that RDForms does not raise also stays as it is, with a warning: any `Error`, `BeforeDragOver`, `BeforeDropOrPaste`, `Layout`,
`Zoom`, `AddControl`, `RemoveControl` or `DropButtonClick`, the `Scroll` of a MultiPage, the `DblClick` of a CommandButton or a CheckBox, a ComboBox's mouse
events, a Frame's key events, and the `Click` of a MultiPage or a TabStrip. So does the `Scroll` handler of the form or of a Frame: RDForms names the event
`ViewScroll`, and gives its distances in pixels.

Two things differ once these handlers run in RDForms. Setting `KeyCode` to 0 in a control's `KeyDown` handler does not stop the key: the control still gets it,
unless it is a ScrollBar. A `KeyAscii` of 0 in its `KeyPress` handler still types nothing. `Unload` does not end an instance of the form: `Form_Terminate` runs
when no variable refers to it any more, and `Form_Initialize` runs once for each instance. A form shown from an explicit instance, `With New Board`, runs both
each time.

#### Lines with a warning

The port rewrites the use of a member only where it knows that the object is a form or a control that RDForms has: the ported form, one of its controls, or a
variable whose class is RDForms' after the port (below). It leaves any other line that RDForms does differently as it is, and writes a warning with the file,
the line, what the port cannot tell and what to write instead. The line number is that of the ported file. A warning about the
form's description gives a line of the `.frm`, as it was before the port. The first words of a warning about the code say what the line does:

|Warning|Example|
|---|---|
|`Does not compile`|`InsideWidth`, in a UserForm's procedure that has a `ScaleWidth` variable: RDForms names the member `ScaleWidth`.|
|`Fails when it runs`|`x.Text = "a"`, where `x` is an `Object` that may be a control of the form: a TextBox's `Text` is `Value` in RDForms.|
|`Runs, but gives another result`|`x.Left = 120`, where `x` is an `Object` that may be a control of the form: RDForms takes pixels.|
|`Never runs`|`UserForm_Scroll`: the handler is `Form_ViewScroll` in RDForms. `ComboBox1_DropButtonClick`: RDForms raises no such event.|

A key, mouse or double-click handler of a UserForm's control that the port leaves as it is does not compile while there is anything in it and its
header is the old one: RDForms passes the parameters by reference. The warning has the header to write.
A `BeforeDragOver`, `BeforeDropOrPaste` or `Error` handler of a control, with anything in it, does not compile either: RDForms never raises these events, so
remove the handler or what is in it.

An RDForms form has members that the old form does not, such as `Zoom` in a VB6 form and `Refresh` in a UserForm. Where the form's code uses one of these
names for something that is not the form's, such as a procedure of a module, the port writes the name of what declares it in front, as in `Module1.Refresh`.
Where no name in front reaches it, the line has a warning, and so does a variable that is not declared and has one of these names. A procedure of the form named
like an event that only the RDForms control has, such as `Text1_Validated`, runs when the control raises it, and has a warning. So does a UserForm's procedure
named `Form_Load`.

These lines are the ones to look for in a VB6 form:

- The `Value` of a CheckBox is True, False or Null, where VB6 has 1, 0 and 2. `If Check1.Value = 1` is never true.
- A `DblClick` handler, of the form or of a control, takes `Cancel As Boolean`. The port writes it in a `Private` handler that no code calls and that has no
  `Cancel` of its own. Any other has a warning: until its header is changed, it does not compile, or never runs when there is nothing in it.
- The `Parent` of a control is what holds it directly, such as a Frame, where VB6 gives the form. The port writes the form where it knows the control.
- An HScrollBar and a VScrollBar are both an `RDForms.ScrollBar`. Code that tells them apart by `TypeOf` or `TypeName` tests the `Orientation` instead: 1 is
  horizontal, and 0 is vertical.
- A handler of an event that RDForms does not raise, such as `Text1_DragDrop` or `List1_ItemCheck`, never runs.
- A ProgressBar raises no `Click`, and has no `Scrolling`.
- The position and the size of a control stay as they are written when the form or its code sets a `ScaleMode` other than twips. They are right when every
  scale is in pixels and no code changes it, and have a warning otherwise.
- `Default` and `Cancel`, where the port cannot tell which button of which form the line means, such as an element of an array that a variable holds. The same
  goes for a form that a function gives, where the port would have to call the function again, and for a form that a module's variable holds, in a `With` block
  on the button. Give the form's `DefaultButtonName` or `CancelButtonName` the button's name instead.
- `Align`, set on a variable, when a Frame or a PictureBox of the form holds a PictureBox or another control with an `Align`. `Align` moves nothing there in
  VB6, and `Dock` docks the control. Where the code names such a control, the port leaves the line, which goes on moving nothing.
- `ZOrder` that brings a Label, an Image, a Shape or a Line over the other controls of its container, or sends another control under them. VB6 always shows
  those four under the others. RDForms puts a control over or under any other.
- `Load` of an element of a control array, and `Controls.Add`. The new control is over the others in RDForms. In VB6, a new Label or Image is under the other
  Labels and Images. The form has one warning for these and for `ZOrder`, which lists them.
- A control that overlaps two docked ones, over the first and under the second. An RDForms form stacks its docked controls in the order they dock in, so it may
  not show both as VB6 did. The warning names the control and the docked control that RDForms stacks the other way round.
- A PictureBox that the code makes with `Controls.Add` is in pixels in RDForms, and in twips in VB6. The port sets its `ScaleMode` to 1 on the same line,
  where the PictureBox is given to a variable or has a name the port can write again. Any other has a warning.

#### The members of a UserForm

In a UserForm, the port moves the Change, Click, BeforeUpdate, AfterUpdate, Enter and Exit handlers, the form's own and the key, mouse and double-click handlers
as described above, and gives the members of the form and of its controls RDForms' names and values. A pixel is 0.75 points:

|Code|Rewritten|
|---|---|
|`TextBox1.ControlTipText = "x"`|`TextBox1.ToolTipText = "x"`|
|`TextBox1.Left = 120`|`TextBox1.Left = 160`|
|`TextBox1.Left = margin`|`TextBox1.Left = margin / 0.75`|
|`TextBox1.Width + 6`|`CSng(TextBox1.Width * 0.75) + 6`|
|`TextBox1.Move 6, 6`|`TextBox1.Move 8, 8`|
|`Me.InsideWidth`|`CSng(Me.ScaleWidth * 0.75)`|
|`TextBox1.TextAlign = fmTextAlignRight`|`TextBox1.Alignment = 1`|
|`If TextBox1.TextAlign = 3 Then`|`If TextBox1.Alignment = 1 Then`|
|`ListBox1.ListStyle = fmListStyleOption`|`ListBox1.CheckBoxes = True`|
|`ComboBox1.List = Array("a", "b")`|`ComboBox1.ItemsSource = Array("a", "b")`|
|`rows = ListBox1.List`|`rows = ListBox1.ItemsSource`|
|`Dim box As MSForms.TextBox`|`Dim box As RDForms.TextBox`|
|`Controls.Add("Forms.Label.1", "box")`|`Controls.Add("RDForms.Label", "box")`, with a warning|

In a UserForm, the port also rewrites the numbers and the constants of MSForms that the code compares such a member with: with `=`, with `<>` or in a
`Select Case`. The line stays as it is, with a warning that lists the old and the new values, where the member is given a variable, a constant of the project
or an expression, or is compared with one, where it is compared with `<` or `>` or with a range, and where its value goes to a variable or a procedure.
RDForms has only the flat and sunken effects, not the raised, etched and bumped ones: a line that gives one of these stays, with a warning, and so does a line
that reads `SpecialEffect`, except on a CheckBox or an OptionButton, which have only flat and sunken.

`ItemsSource` is every row of a `ListBox` or a `ComboBox` at once. It takes an array of one dimension, or of two with the rows first, and gives one of two
dimensions, from 0. A `List` with an index, as in `ListBox1.List(0)`, keeps its name.
The `List` of an empty list is `Null` in MSForms, and its `ItemsSource` is `Empty` in RDForms: `IsNull` of it is `False` there, and the port gives no warning.
These lines stay as they are, with a warning:

- A `List` with no index where the port cannot tell the class of the object, such as an `Object` variable or a control whose name the code computes.
- A `Column` with no index of a `ListBox` or a `ComboBox`, as in `ListBox1.Column = values`. Its array has the columns first, and RDForms has no `Column`.

#### Classes in the other modules

The classes of a form's library, such as `MSForms.TextBox` and `VB.TextBox`, are rewritten in every module of the project, and so are the members and the
lengths of the variables, parameters, functions and record fields that are declared as one. When the port rewrites them depends on the other forms:

|Project|Classes in the other modules|
|---|---|
|No other form of the same kind is left|Rewritten: `Public Sub Fit(box As MSForms.TextBox)` becomes `Public Sub Fit(box As RDForms.TextBox)`.|
|Another form of the same kind is not ported yet|Kept, with a warning, as the variable may hold a control of that form. The port of the last form rewrites them.|

A `ListBox` that the code names alone, as a control of the form or as a variable, gets the name of its value only where the code reads or assigns the value:

|Code|Rewritten|
|---|---|
|`text = list`, `Debug.Print list`, `If list = "a" Then`|`list.SelectedValue`|
|`If list Is Nothing Then`, `all.Add list`, `TypeName(list)`|Kept: the code uses the object.|
|`item.Attach list`, where `item` is an `Object`|Kept, with a warning: the port cannot tell whether `Attach` reads the value.|

Check by hand each `IsNull` of a `ListBox` that the code reaches in another way than by the control's name or a `ListBox` variable, such as through a
`Collection`, an `Object`, `Variant` or `Control` variable, `Me("List1")` or `Controls("List" & i)`. When nothing is picked, it is `True` in MSForms and
`False` in RDForms, and the port gives no warning there.

A `MultiPage` or a `TabStrip` named alone stands for its pages or its tabs:

|Code|Rewritten|
|---|---|
|`book(0).Caption`, where `book` is a `MultiPage`|`book.Pages(0).Caption`|
|`strip(0).Caption`, where `strip` is a `TabStrip`|`strip.Tabs(0).Caption`|
|`item = book`, where `item` is a `Variant`|Kept, with a warning: RDForms gives the selected index there.|

Once the last UserForm of a project is ported, the project no longer uses MSForms, and every name of that library becomes RDForms':

|Code|Rewritten|
|---|---|
|`Dim box As TextBox`|`Dim box As RDForms.TextBox`, unless the project has a class named `TextBox`|
|`If TypeOf item Is MSForms.CheckBox Then`|`If TypeOf item Is RDForms.CheckBox Then`, whatever `item` is declared as|
|`Dim edge As MSForms.fmBorderStyle`|`Dim edge As RDForms.fmBorderStyle`|
|`edge = MSForms.fmBorderStyleSingle`|`edge = RDForms.fmBorderStyleSingle`|

`rdc port` then removes the reference to MSForms from the `.rdproj`, unless the code still names the library. Port all the UserForms of a project together, by
giving `rdc port` its folder. An RDForms variable takes no control of a worksheet: the `Set` raises error 13 (Type mismatch), and a `TypeOf` of an RDForms
class is False for one.

These have a warning:

- A name that RDForms does not have, such as `MSForms.IReturnBoolean`. It stays as it is, and so does the reference.
- A `New` of a font or of a `DataObject`. It is rewritten, but RDForms makes neither with `New`: set the members of a control's `Font`, and use `Clipboard`
  for the text of the clipboard.
- A `Declare` of `ConnectToConnectionPoint`, which connects the events of a control by the identifier of an interface. RDForms' controls have no such
  interface: declare a `WithEvents` variable for each control instead.

The ported form's own file has RDForms' names at once, even while other forms are not ported, such as `As RDForms.TextBox` for `As MSForms.TextBox`. Code of
a form that is not ported then cannot pass its MSForms controls to a procedure of the ported form.

A class with no library in front, such as `As Control` or `As TextBox`, is RDForms' as soon as a project that uses MSForms has a ported form. Wherever the
class stays MSForms', in the UserForms that are not ported too, the port writes `MSForms.` in front of it.

The port does not change another project that the workspace references: where its public members take or return MSForms controls, port that project's code by
hand.

A `WithEvents` variable whose class is rewritten has its handlers rewritten too, in any module, like those of the form's own controls. While another form
is not ported yet, a class module keeps its handlers too. Each one that RDForms treats differently has a warning, with the header to write for a control of a
ported form.

#### Added controls and `Show`

RDForms adds a control hidden and does not name it, and its `Controls.Add` takes the container as the third argument, where a UserForm's takes `Visible`. The
port rewrites the ProgID, and the warning says what is left to do: `Me.Controls.Add("Forms.Label.1")` needs a name, and then `Visible = True` on the control. An
RDForms form's `Controls` holds the controls in its frames and pages too. The lengths and the ProgIDs reached through the `Controls` of a `Frame` or a `Page`
keep their warnings.

In a UserForm, the port also warns, once for the form, about a `ZOrder` or a `Controls.Add` that reaches another kind of control, as Microsoft Forms always
shows a ListBox over every other control, and a Frame or a MultiPage over all but a ListBox. It warns about the `InsideWidth` and `InsideHeight` of a Frame or a
Page, which has neither in RDForms, and about any other member that RDForms does differently.

A UserForm's `Show` waits until the form closes or hides, unless its `ShowModal` is False. An RDForms form's `Show` does not wait. So that the code still waits,
the port writes `Board.Show` as `Board.Show vbModal`. A `Show` with an argument stays as it is, as does the `Show` of a UserForm whose `ShowModal` is False. A
`Show` with no argument, of an object that may be the form, has a warning. In new code, show a form from an explicit instance: `With New Board`, then
`.Show vbModal`.

#### What is not ported

A handler the port cannot move, for example because the module already uses its new name, stays as it is, with a warning. A string that names a renamed
handler, as in `CallByName Me, "Check1_Click", VbMethod`, also stays, with a warning.

A UserForm whose `.frx` is missing, cannot be read or is not named is ported with no controls, and a warning says how to port it again.

A form is refused, and nothing of it changes, when a module of its project has a syntax error, when a `.rdform` or a `.xaml` of its name exists, or when the
form cannot be read. An `MDIForm`, a `UserControl` and a `PropertyPage` are not ported.

A refused form does not keep the others from being ported. The last line gives the number of forms ported and of warnings. The exit code is 0 when every form
was ported, with or without warnings, and 1 otherwise. There is no command that takes a ported form back to a `.frm`: commit the project first.

#### From the editor

In an editor connected to RDCore, open the `.frm` and choose the source action **Port to RDForms**. It ports that one form as `rdc port` does. Save the form
first: a form with unsaved changes is refused.

A message gives the number of warnings, and the RDCore output has each one, with its file and line when it has a line. The changes are made in the editor,
which may save the files itself: save any file that is still unsaved.

A form is also refused when its text in the editor is not the text of its file. This happens when the editor reads the file in another encoding: accented
letters look wrong. Reopen the file with the encoding the message names, without saving it, then port it.

If the editor makes only a part of the changes, a message says so: undo that part.

### Installing the platform

`rdc install` installs the platform it runs from, such as a release archive you unpacked, for your user account. The IDE add-in installs the
platform in the same place, so each one uses what the other installed.

- It copies the platform into `RDCore/Platform/versions/<version>/` in your local application data folder: `%LOCALAPPDATA%` on Windows,
  `~/.local/share` on Linux, `~/Library/Application Support` on macOS. A version that is installed already is not copied again, and no version
  is removed.
- It copies into that version each extension installed in the current version that it can run: one built on a compatible RDCore.SDK, for the
  same system. It names each extension it leaves behind, which stays in the version it was installed in.
- It makes that version the current one, unless the current version is newer.
- It puts the current version's `rdc` on your PATH, in place of an earlier version's. On Windows, it adds the version's folder to
  your user `Path`. On Linux and macOS, it links `~/.local/bin/rdc` to it; when `~/.local/bin` is not on your PATH, it adds a block of lines that
  puts it there to `~/.profile` (Linux) or `~/.zprofile` (macOS). Open a new terminal to use it.

|Option|What it does|
|---|---|
|`--path-only`|Only puts the current version's `rdc` on your PATH.|
|`--no-modify-path`|Installs the platform without changing your PATH or your profile.|

The exit code says how the installation went:

|Exit code|Meaning|
|---|---|
|`0`|The platform is installed.|
|`1`|It is not: the folder `rdc` runs from is not a whole platform, no version is installed (`--path-only`), or `~/.local/bin/rdc` is a file of your own. The message says which.|
|`2`|The options are not valid.|

### Installing an extension

`rdc install <package>` installs an extension package into the platform `rdc` runs from. The package is refused, and nothing is written,
unless:

- the platform allows the extension: `rdc config Platform.Extensions.Allowed <title>`;
- the extension is built on an RDCore.SDK the platform can run, for the platform's system;
- its files are the ones its manifest lists, each unchanged.

A newer version replaces the installed one, and an older one is installed only with `--force`. The extension the platform bundles is not
installed from a package. `rdc uninstall <title>` removes an installed extension. When the extension is in use, neither command
changes it: stop the platform, then try again.

|Exit code|Meaning|
|---|---|
|`0`|The extension is installed, or removed.|
|`1`|It is not: the folder `rdc` runs from is not a whole platform, or the package or the extension is refused. The message says why.|
|`2`|The options are not valid.|

### Signing in to the marketplace

> [!NOTE]
> **Not available yet.** This command arrives with the extension marketplace. Until then, `rdc login` says so and exits. Nothing else in `rdc` needs an account.

`rdc login` opens your browser on Microsoft's sign-in page and waits for you to come back, for five minutes at most. Ctrl+C cancels. Signing in with another
account replaces the first. No other command starts a sign-in.

`rdc login --device` is for a machine with no browser. It shows an address and a code, which you type in a browser on any machine.

> [!WARNING]
> Type only a code you asked for yourself. A code someone else sends you signs them in with your account.

The sign-in is kept in the system's protected store, and never in a plain file:

|System|Store|
|---|---|
|Windows|A file in `%LOCALAPPDATA%\RDCore\Marketplace` that only your Windows account can decrypt.|
|macOS|Your Keychain.|
|Linux|Your keyring, through `libsecret`.|

On a system with no protected store that works, such as a Linux system with no keyring, `rdc login` warns you and still takes you through the sign-in. It keeps
nothing, and exits with 1.

`rdc logout` removes it from this machine, with or without a network. Your browser can stay signed in to Microsoft.

|Exit code|Meaning|
|---|---|
|`0`|You are signed in, or for `rdc logout`, nobody is on this machine.|
|`1`|There is no marketplace yet, or the sign-in failed, was cancelled, or could not be kept or removed. The message says which.|
|`2`|The options are not valid.|

### Publishing an extension

`rdc publish-ext <project> --title <Title>` makes the package of an extension from its host project, the `.csproj` or the folder that
holds it. It runs `dotnet publish` for one system, framework-dependent, writes the extension's manifest as `rdc describe-ext` does, and packs
the published folder into `<Title>-<version>-<rid>.zip`. The title is the name of the extension's folder under the platform's `Extensions`
folder. Unlike `describe-ext`, it packs an extension built on any RDCore.SDK version: the platform that installs the package checks it.

|Option|Effect|
|---|---|
|`--rid <rid>`|The runtime identifier to publish for, such as `linux-x64`. This machine's by default.|
|`--configuration <name>`|The build configuration. `Release` by default.|
|`--output <folder>`|The folder the package is written to. The current folder by default.|
|`--description <text>`|The manifest's description. The assembly's description by default.|
|`--install`|Installs the package into the platform `rdc` runs from once it is written, as `rdc install <package>` does.|
|`--force`|With `--install`, installs the package over a later version.|
|`-- <arguments>`|The arguments after `--` go to `dotnet publish`, such as `-p:` properties.|

|Exit code|Meaning|
|---|---|
|`0`|The package is written, and with `--install`, installed.|
|`1`|It is not: the project is not found, or `dotnet publish`, the manifest or the pack fails. The message says which. With `--install`, the exit code is the one of `rdc install <package>`.|
|`2`|The options are not valid.|

---
[ACCUEIL](index.fr.md) • [HOME](index.md) | ℹ️ [BIENVENUE](introduction.fr.md) • [WELCOME](introduction.html) | 🧩 [BÂTISSONS](getting-started.fr.md) • [BUILD](getting-started.html) | [**RD-VBAL**](/RDCore/specs/rd-vbal.html) | [SDK](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.html) | 🌐 [rubberduckvba.ca](https://rubberduckvba.ca)

---
