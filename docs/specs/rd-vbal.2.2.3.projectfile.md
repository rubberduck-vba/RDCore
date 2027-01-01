# 2.2.3 ProjectFile

> [!NOTE]
> This specification may be incomplete at this time.

RD-VBA discovers a _file system folder_ as a _workspace folder_ when the folder contains a text file named `.rdproj` that can be successfully _deserialized_ into a [`ProjectFile`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.ProjectFile.html). That folder is then the _root_ of that _workspace folder_.

A folder that contains no `.rdproj` is the project it holds: RD-VBA synthesizes one in memory ([`IProjectFileLoader.LoadOrSynthesizeAsync`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Workspace.IProjectFileLoader.html)), and opening the folder writes nothing into it.

- Every module file of the workspace's language (`SupportedLanguage.ModuleFileTypes`) under the folder, at any depth, is a module. A folder whose name starts with a dot (`.git`, `.github`) is not searched, nor a link to another folder.
- A language's module files are its source files (**RD-VBAL §2.0.2.1.1**), except in BASIC: the modules of a workspace the interactive shell opens are RD-VBA's standard, class, UserForm and document modules (`.bas`, `.cls`, `.frm`, `.doccls`). Neither its `.rdc` programs nor the code of an RDForms form (`.rdform`) is a module.
- A folder that holds exactly one Visual Basic 6 project (a `.vbp`) directly under it, and no project group (a `.vbg`), is that project's: the synthesized project names the `.vbp` as its `SourceProject`, so its language is VB6.
- No module has a `Super`: a `.doccls` is the class or standard module its text makes it, and the code of no host's document.
- Each folder that holds a module, at any depth, is a folder of the project.
- Paths are relative to the root, separated by `/`, in ordinal order. Of two files that declare the same `VB_Name`, the first in that order is the module (**RD-VBAL §2.2.3.3**).
- The project is named after the folder when the folder's name is a valid _identifier name_ other than `VBA`, and `VBAProject` otherwise, as the VBE names a new project.

The interactive shell, given no workspace, runs in a scratch one of its own: a project named `VBAProject` that lists no module. The shell's program is the module of its document, defined in the environment host as the session's own module: `Program` for the scratch document `Program.rdc`, or the name of the file the program is loaded from or saved as. MS-VBA refuses a module named as its project ("Name conflicts with existing module, project, or object library"), so the two names differ. `VBAProject` is the name that a project-qualified reference to the program's members uses (`VBAProject.Program.Main`), and the name that `Err.Source` and the dialogs' title give.

A project's name is the language core's default until a client gives it another: a client may rename its project, `Untitled1` say, as an IDE names a new project on startup. The name the platform reports follows the project file. When the `.rdproj` names the project anew, the workspace is reloaded and the environment host composes its session again, so that `Err.Source`, a dialog's default title, the session's status and a project-qualified reference all give the new name. A host whose program is running keeps its session, and the name it had, until it composes the session again.

> [!NOTE]
> **Not implemented.** No request of the platform renames a project. The language server is the only writer of a `.rdproj`, so a client renames its project only by changing the file outside the editor, which the platform reads as any other change to its project file ([**RD-VBAL §2.0.2**](rd-vbal.2.0.2.client-server-capabilities.md)).

The synthesized project is written to `.rdproj` on its first change, a file the client created, renamed or deleted (see [**RD-VBAL §2.0.2**](rd-vbal.2.0.2.client-server-capabilities.md#workspacedidcreatefiles-didrenamefiles-and-diddeletefiles)), and is a project file like any other from then on. The language server is the only writer of a `.rdproj`.

```javascript
{
  "Version": "1.5",
  "Configuration": [],
  "ProjectInfo": RDCoreProject
}
```

|Member|Type|Description|
|---|---|---|
|`Version`|`string`|The version of the `.rdproj` format the file is written in, as _major.minor_ ([§2.2.3.0](#2230-the-formats-version)). It is not the version of RDCore. A file written by hand may leave it out or leave it empty.|
|`Configuration`|array of `string`|The locations (relative paths) of any configuration files to bind at run-time.|
|`ProjectInfo`|[`RDCoreProject`](#2231-rdcoreproject)|An object that describes the content of an RD-VBA project.|

> [!TIP]
> This model is intended to natively support VB6 _project files_ (`.vbp`).

## 2.2.3.0 The format's version

A `.rdproj` says which version of its own format it is written in, and that version changes only when the format does. The format is at version `1.5`. Each version adds to the one before it:

|Version|Adds|
|---|---|
|`1.1`|The project's `build` section ([§2.2.3.1](#2231-rdcoreproject)).|
|`1.2`|The project's `Make` section and the `ConsoleApplication` output type ([§2.2.3.1](#2231-rdcoreproject)).|
|`1.3`|References to other projects of the workspace: a reference's `IsProject` ([§2.2.3.2](#2232-rdcorereference)).|
|`1.4`|A reference that may be written as its name alone, `"MSForms"`, in a file written by hand ([§2.2.3.2](#2232-rdcorereference)). RDCore reads it, and writes every reference as an object.|
|`1.5`|The project's `ScreenUnit`, `Pixels` or `Twips`: the unit of `VB.Screen`, a choice for a Visual Basic 6 project that has RDForms forms. An RDCore of the format `1.4` keeps it and does not apply it.|

A change that an older RDCore can read, such as a new member, raises the second number: `1.6`. A change it cannot read raises the first: `2.0`. So a project written by a later RDCore opens in an earlier one, unless the format changed in a way the earlier one cannot read.

RDCore opens a project file whatever version it says:

- **The same format, or an older one.** The project opens. An older file is written in the current format the next time RDCore saves it.
- **A newer second number** (`1.6` when RDCore writes `1.5`). The project opens, and RDCore notes it in its log and shows the user a warning. The members it does not know are kept as they are, and written back when it saves the file, along with the file's version: the RDCore that wrote them finds them there.
- **A newer first number, or a version that is not one** (`2.0`, or `v1`). RDCore notes it in its log, shows the user a warning, and reads the file as best it can. If it can read it, the project opens. When it saves the file, it keeps the file's version and the members it does not know, but it writes the members it knows the way its own format has them. If the newer format changed what one of those means, saving in the older RDCore loses that change.

Only the first two numbers count: `1.0.0` is the format `1.0`. Before the format had a version of its own, RDCore stamped a project file with its own version, `1.0.0` or a `0.1.x` version: those files are in the format `1.0`, and open. RDCore reads a `build` section in a file of the format `1.0` as the format `1.1` has it.

A project file that cannot be read at all, because it is not JSON or a member is not what the format says it is, does not open. Instead, RDCore offers to regenerate it from the source files of its folder, the same way it builds a project for a folder that has no project file. It always asks first, because what only the project file says, such as the project's references, is lost.

- **You accept.** The file as it was is kept next to it, as `.rdproj.bak` (or `.rdproj.1.bak` and so on, if that name is taken), and the new file replaces it.
- **The new file cannot be written.** The old one is put back as it was, and the project does not open, as if you had not accepted.
- **The old one cannot be put back either.** It stays as the `.bak` file, and RDCore says so, and what to rename it to.
- **You decline.** Nothing changes, and the project does not open until the file is fixed.

Who is asked:

- **An IDE** asks in its own window, but only if it says it can answer while the project opens (`answersDuringInitialize`, [**RD-VBAL §2.0.2.1.3**](rd-vbal.2.0.2.client-server-capabilities.md#20213-what-the-server-asks-before-it-answers-initialize)). One that does not say so is not asked, and the project does not open.
- **The `rdc` shell** asks at its prompt, but only when someone is typing at it: a script piped into `rdc` is not asked, and none of its lines is taken for an answer. A question that comes while you are typing a line waits until you enter it, so your keys stay on the line.
- **Under `--unattended`**, nobody is there to answer, so nothing is asked: the project does not open, and RDCore says why.

## 2.2.3.1 RDCoreProject

[`RDCoreProject`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.RDCoreProject.html) is a _serializable_ model representing an RD-VBA _project_.

```javascript
{
  "Name": "",
  "References": [RDCoreReference],
  "Modules": [RDCoreModule],
  "OtherFiles": [RDCoreFile],
  "Folders": [],
  "SourceProject": "MyProj.vbp",
  "build": { "entryPoint": "Module1.Main" },
  "Make": { "Title": "Inventory", "Major": 1, "Minor": 2, "Revision": 0, "CompanyName": "Contoso" }
}
```

|Member|Type|Description|
|---|---|---|
|`Name`|`string`|The name the project file was _serialized_ with.|
|`References`|array of [`RDCoreReference`](#2232-rdcorereference)|The project references.|
|`Modules`|array of [`RDCoreModule`](#2233-rdcoremodule)|The project source files.|
|`OtherFiles`|array of [`RDCoreFile`](#2234-rdcorefile)|Any non-source files included in the project.|
|`Folders`|array of `string`|The names of all the folders in the project, whether they contain source code files or not.|
|`SourceProject`|`string`, optional|The Visual Basic 6 project (`.vbp`) the project was imported from, by its path relative to the folder of the `.rdproj`. The import writes it, a second import of the project keeps it, and nothing else changes it. It is what makes a project an _imported_ one: a `.vbp` next to a `.rdproj` that does not record it is not an import. Absent for a project that was not imported.|
|`build`|object, optional|What the project builds into, and where its program starts ([`ProjectBuild`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.ProjectBuild.html)). Its `outputType`, read in any case, is `Application`, a program, `ConsoleApplication`, a console program, or `Library`, which is not run. Any other value, or none, is `Application`. A console program starts as any program does, and its run gets the console's user interface: `InputBox` prompts and `MsgBox` shows its message in the console, as the `rdc` shell does. Its `entryPoint` is the procedure `rdc run` and `rdc build` start the program at, as `Module.Procedure` or `Procedure`. With none, the program starts at the `Sub Main` of the one standard module that declares one. A `build` that is not an object is no section. Absent for a program that starts at its `Sub Main`. Added in the format `1.1`. `ConsoleApplication` is in the format `1.2`: an RDCore of the format `1.1` reads it, and writes it, as `Application`.|
|`Make`|object, optional|What Visual Basic 6.0's Make tab has ([`ProjectMake`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.ProjectMake.html)): the program's `Title`, its version as `Major`, `Minor` and `Revision`, and its six version strings `Comments`, `CompanyName`, `FileDescription`, `LegalCopyright`, `LegalTrademarks` and `ProductName`, each named as the `App` property that gives it. Each member is optional, and written only when it is set. A version number is read only as a whole number from 0 to 9999, the range Visual Basic 6.0 takes, and a title or a version string only as a string; any other value is ignored, and a project file is never refused for it. A `Make` that is not an object is ignored. A member the platform does not know is kept. Absent for a project that has none. Added in the format `1.2`.|
|`ScreenUnit`|`string`, optional|The unit of `VB.Screen`, `Pixels` or `Twips`, read in any case: a choice for a Visual Basic 6 project that has RDForms forms, `Twips` when absent. Ignored in any other project ([**RD-VBAL §6.5**](rd-vbal.6.5.vb-screen-object.md#the-unit-of-the-project)). Any other value is ignored and is not written back, and a project file is never refused for it. Added in the format `1.5`.|

> [!IMPORTANT]
> The `Name` of a project **must** be a valid _identifier name_. It **should not** be `VBA`, or any other _reserved identifier_ name. A project whose `Name` cannot be the name of a file (`..\App`, `NUL`) opens and runs, and `rdc build` and `rdc compose` refuse to write under that name.

The rule is worded "should not" because whether a _source project_ can reference a _different project_ that has the same name is explicitly specified as _host-dependent_ behavior. An RD-VBA _host environment_ **should** explicitly deny the addition of any such ambiguous project reference.

The _standard library_ symbols are present in a project whether or not its `.rdproj` mentions the library at all (see [**RD-VBAL §6.0** Standard Library](rd-vbal.6.0.standard-library.md)). It is RDCore's own, in every dialect, and is no reference: RDCore writes none to it in a `.rdproj` - a new project, one a folder makes up, or one imported from a VB6 project. A `.rdproj` that lists it anyway, with the path of Office's `VBE7.DLL`, is read without it, and written without it.

## 2.2.3.2 RDCoreReference

[`RDCoreReference`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.RDCoreReference.html) describes a _reference_ within a _project_. The project's `References` list has each reference in either of two forms, as the lists of modules and files do ([§2.2.3.3](#2233-rdcoremodule)). A reference that is a name and nothing else may be written as its name alone, which is for a file written by hand; any other is an object:

```javascript
"References": [
  "MSForms",
  "stdole",
  { "Name": "NavalLib", "IsProject": true }
]
```

Either form is read, and the two can be mixed in a list: `["MSForms", "stdole"]` is read as `[{ "Name": "MSForms" }, { "Name": "stdole" }]`, the case of each name as it is written. RDCore writes every reference as an object, `{ "Name": "MSForms" }` for a name alone, and keeps a member it does not know, so that a `.rdproj` it saves is read by every RDCore of the format `1.x`. The name alone is read from the format `1.4`: an earlier RDCore cannot read a file written by hand with one.

The object has these members:

```javascript
{
  "Name": "",
  "Guid": "",
  "AbsolutePath": "",
  "Major": 0,
  "Minor": 0,
  "IsUnremovable": false,
  "IsProject": false
}
```

|Member|Type (default)|Description|
|---|---|---|
|`Name`|`string`|The _identifier name_ (token) used in workspace source code to reference this library.|
|`Guid`|`string`|The identifier of the type library the reference is to, optional. When it is given, the library is the description made from that type library; when it is empty, the library of `Name`.|
|`AbsolutePath`|`string`|The full path to the physical location of the referenced library, if it exists. An import of a `.vbp` resolves the path VB6 writes relative to the `.vbp`'s folder (`..\..\Windows\System32\FM20.DLL`), so that it names the same file wherever the project is moved.|
|`Major`|number, optional|The _major_ version number of the referenced type library. With a `Guid`, the description must have this major version. With a `Guid` and no `Major`, the library is the description of the highest version of the identifier.|
|`Minor`|number, optional|The _minor_ version number of the referenced type library. With a `Guid`, the description of exactly this minor version is the library, and otherwise the one of the highest minor version above it. With no `Minor`, the library is the description of the highest minor version of `Major`. A `Minor` with a `Guid` and no `Major` is not valid, and the reference is not resolved.|
|`IsUnremovable`|boolean (`false`)|A _soft indicator_ marking the reference as _unremovable_ from an LSP _client_.|
|`IsProject`|boolean (`false`)|Whether the reference is to another project of the workspace, by its `Name`, rather than to a library. Added in the format `1.3`.|

A reference to a library that cannot be loaded does not stop the project from opening, and the types of that library are unknown to the project's code. The language server shows the user one warning with the project's name, each library with the reason it did not load, and the path of the `.rdproj`. It shows it again only when the project's references change. Each such reference also has a warning on its own text in the `.rdproj` ([`RDC31004`](../diagnostics/rdc31004.md)).

### References to projects

A reference to a project (`IsProject`) names the one project of the workspace whose `.rdproj` has that `Name`. A name that no project has, or that two projects share, names none. The referencing project's names are bound among the names that project gives it, at the precedence of the reference:

|Module|Its names that the referencing project sees|
|---|---|
|Class module with `VB_Exposed = True` (**MS-VBAL §5.2.4.1.1**)|The class, its default instance when its `VB_PredeclaredId` is `True` (below), and its `Public` variables, procedures and `Enum`s.|
|Procedural module without `Option Private Module` (**MS-VBAL §5.2.1.4**)|The module, and its `Public` or `Global` variables, constants, procedures, `Enum`s and user-defined types (**MS-VBAL §5.2.3**, and **MS-VBAL §5.3.1** for procedures).|
|Any other module|None.|

The members of a referenced project's global class module are not names of the referencing project: they are called through an object
([**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md#class-members-are-not-global-names)). A `Friend` member is a name of its own project only. The names of what the referenced project references are not names of the project that references it. Projects that reference one another in a circle, directly or through other projects, are a circular reference of projects (`RDC31001`); the reference that closes the circle gives no names.

The language server binds the names a referenced project gives in every project of the workspace: for completion, hover, go to definition, references,
rename, and the types that declarations name. The environment host defines them in the referencing project's session, beside the session's own modules:
a `Module1` of the referenced project is another module than the session's own `Module1`, which keeps the name.
`rdc run`, `rdc build` and `rdc bench` compose a referenced project through the same walk of its references as the language server, so the types that
declarations name are bound as in the editor, and a project referenced twice is composed once.

A referenced project is a source project (**MS-VBAL §4.1**): the environment host loads its code once every module of the session is defined, and runs it when the referencing project's code calls into it. Its code binds to the names its own project's modules declare, the classes it does not expose included, and to none of the referencing project's modules. `Me` in its code is the class the code is in, even where the referencing project has a class of the same name. Its code also binds to the libraries its own project references, ranked by the precedence of its own references, and to the projects its own project references, which the session loads with it, at any depth and each once. A library that only the referenced project references is not a name of the referencing project's code, which needs a reference of its own to name it. `rdc run` and `rdc build` evaluate the `#If` directives of its modules with its own conditional compilation arguments, not those of the referencing project. What is wrong with its code refuses a run as an error in the session's own code does, and is reported under the referenced project's name.

The members of an exposed class bind in the referencing project's code as the members of its own classes do (**MS-VBAL §5.6.12**): through a variable declared as the class, through a variable declared as an interface the referenced project exposes, and through the class's default instance. The environment host composes each class from its members once they are defined, by its identity, so a class of the session's own project with the same name keeps its own members. A name the class does not declare is still none of its members.

The default instance of an exposed class whose `VB_PredeclaredId` is `True` (**MS-VBAL §5.2.4.1.2**) is a name of the referencing project too, named as the class: `Board.Reset` names `Reset` on the default instance of the referenced project's `Board` (`ReferencedProjectSymbols.DefaultInstanceOf`, at the address [`SymbolUri.DefaultInstance`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Model.Symbols.SymbolUri.html) gives it). This is an RD-VBA addition: among a referenced project's names, **MS-VBAL §5.6.10** lists the members of a global class module's default instance, and no default instance itself. The session's own default instance of the same name keeps the name. The environment host defines the referenced instance once and keeps the object it holds, until the class is sent again without `VB_PredeclaredId`, which removes it. The default instance of a class that is not exposed is a name of its own project's code only.

> [!NOTE]
> **Not implemented.** A referenced module that is edited while a session runs is defined again in its own project's session only: the referencing session keeps the module as it was loaded.

A reference with a `Guid` is resolved against the library descriptions that ship with the platform, without the Windows registry: each description states the identifier and version of the type library it was made from. A reference whose identifier and version match no description cannot be resolved, and the library of its name is not used in its place ([**RD-VBAL §2.3.1.2** Session Services](rd-vbal.2.3.1.2.session-services.md#the-library-a-reference-is)).

The order in which project references appear in the `.rdproj` file of a _workspace folder_ determines their _reference precedence_: a reference that appears earlier has the higher precedence (**MS-VBAL §4.1**), and the `VBA` standard library comes before every reference the file lists (see [**RD-VBAL §2.3.1.3** Name Resolution](rd-vbal.2.3.1.3.name-resolution.md#reference-precedence)).

[`IRuntimeSession`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IRuntimeSession.html)`.References` is the runtime-facing view of the `.rdproj` `RDCoreReference` list (see [**RD-VBAL §2.3.1.2** Session Services](rd-vbal.2.3.1.2.session-services.md)).

## 2.2.3.3 RDCoreModule

[`RDCoreModule`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.RDCoreModule.html) describes the modules (source files) of a _workspace folder_. A standard or class module is its path, relative to the root; a document module is an object that also says its document:

```javascript
"Modules": [
  "Module1.bas",
  "Shapes/Disc.cls",
  { "RelativeUri": "Sheet1.doccls", "Super": "ExcelWorksheet" }
]
```

|Member|Description|
|---|---|
|`RelativeUri`|The path of the module's source file, relative to the root of the _workspace folder_, separated by `/`.|
|`Super`|A `string` value that can be parsed as a member of the [`DocClassType`](#22331-docclasstype-enum) enumeration: `"ExcelWorksheet"`. A number (`2`) is read the same, and written as the name.|

A module whose `Super` is set is a _document module_, whatever its text and its file name say: its export (a `.doccls`, or a `.cls` from the VBE) has no header that would say so. Any other module is a class module when its text has a `VERSION` header, and a standard module otherwise. The environment host and the language server decide it the same way ([`ModuleKinds.Of`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Workspace.ModuleKinds.html)). An object with no `Super`, or a `null` one, is read as the module's path alone.

> [!IMPORTANT]
> A module's name **must** be unique within its _project_. A project is its own namespace: two projects of a _workspace_ can each have a `Module1`.

A client can open several folders (**LSP 3.17** `workspaceFolders`). The first is the project the platform runs, and each other folder that is a project's is a project that is analyzed - diagnostics, navigation, completion - and not run. The first folder is always a project. A later folder that holds a `.rdproj` of its own is a project, imported or native, even when another project lists files in it: a file two projects list is a module of each. A later folder that holds no `.rdproj` is only a place for sources when a project loaded before it lists files in it, and a project when none does. This is read when the workspace is loaded. The folders are the bounds of the workspace: a module path that climbs out of the project's folder (`..\Shared\Util.bas`) is accepted when a folder of the workspace holds the file, and is refused, and reported to the client, otherwise. A path that leads to another machine or to a device, by its text (`\\host\share\Util.bas`, `//host/share/Util.bas`, `\\?\`, `\\.\`) or through a link on its way from the project's folder, is refused in every project, imported or not. Nothing is asked of that machine: the project opens without the file, and the client is told. The files a project is read from are no exception: a `.rdproj`, a `.vbp` or a `.rdworkspace` that is a link to another machine is refused by name, and the folder is not opened as if it had none; an `appsettings.json` that is one sets nothing. A project opened from a share may list the files of that share, and a mapped drive is a drive as any other. Only the first project is run: the others get the language server's analysis, and not the environment host's. A file that two projects list is one document, and a module of each project - with a copy of its own, as in Visual Basic 6: each project reaches its own copy's `Friend` members and `Private` classes, with module-level state of its own. The diagnostics of the document are the first project's that loaded it, since a client keeps one set of diagnostics for a document. A file the client renames (`workspace/didRenameFiles`) is listed under its new path by every project that lists it, each in its own `.rdproj`; a project other than the first is not reloaded by the other file operations (create, delete) yet. _Known limit:_ only the first project's libraries are resolved: the other projects see the standard library and their own modules, and a name from a library they reference is not found (nothing tells the client yet).

A module's name is its `VB_Name` _attribute_ (see [**RD-VBAL §3.1.1** Attributes](rd-vbal.3.1.1.attributes.md)), not its file name: a project file does not say it.

### 2.2.3.3.1 DocClassType Enum

> [!NOTE]
> This `enum` type is an extension point: it is intended to be extended as additional _document modules_ are explicitly supported.

The [`DocClassType`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.DocClassType.html) enumeration defines constants that map _document modules_ to the class of the host library their document is an object of ([`ModuleKinds.HostClassOf`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Workspace.ModuleKinds.html)):

|Name|Value|Host class|
|---|---|---|
|`Unknown`|0|none: a host RD-VBA does not know|
|`ExcelWorkbook`|1|`Excel.Workbook`|
|`ExcelWorksheet`|2|`Excel.Worksheet`|
|`AccessForm`|3|`Access.Form`|
|`AccessReport`|4|`Access.Report`|
|`WordDocument`|5|`Word.Document`|

A name or a number the enumeration does not have reads as `Unknown`: the project still loads.

_Document modules_ can only be added to a VBA project via the _host application_ that defines them: in MS-VBA, the project lives inside the host's document, and a document module belongs to the host. The _VBIDE Extensibility API_ exports one as a `.cls` file, which would re-import as a _class module_. Rubberduck (the VBE add-in) exports what the code pane shows of one, with no attributes, to a `.doccls` file. Neither says what the module is; the project file does (`Super`), and nothing else - no module name, file extension or event handler makes a module a document module.

RD-VBA is not hosted: it runs VBA outside of any host application, and automates an application from the outside. A document module is therefore loaded **for analysis only**:

- It is a class module, so `Me` is valid in it. Its code names the members of its host's class: `Me.Range("A1")` and an unqualified `Range("A1")` in a worksheet's module bind to `Excel.Worksheet.Range`, after the module's own members, when the project references the host's library. Those members are found through the library's class; none is declared again as a member of the module.
- No program creates one of its objects (`New Sheet1` is _Invalid use of New keyword_, as in MS-VBA), it has no default instance (`Sheet1.Foo` in another module names nothing), and no event of its host is raised for it. Its code never runs.
- RD-VBA never starts or attaches to the host application on a document module's behalf. An application process starts only when workspace code creates one.

> [!NOTE]
> RD-VBA cannot create a `Workbook` host document, nor a `Worksheet` module in its `Sheets` collection, because that is the responsibility of _Microsoft Excel_.

> Code that handles a document's events holds the document in a `WithEvents` variable of the host's class (`Private WithEvents AutomationSheet As Excel.Worksheet`), from an application the workspace code automates, and handles `AutomationSheet_Change` instead of `Worksheet_Change`.

## 2.2.3.4 RDCoreFile

[`RDCoreFile`](https://rubberduck-vba.github.io/RDCore.SDK.Protocols/api/RDCore.SDK.Workspace.RDCoreFile.html) describes additional (non-source) files contained in a _workspace folder_, but not necessarily given to a _language server_ for processing.

> [!TIP]
> For example, an `RDCoreProject` could include `README.md`, `CONTRIBUTING.md`, and `LICENCE.md` text/markdown files as `RDCoreFile` entries. These files would always be bundled with the project, but ignored by the RD-VBA _language core_.

A file is its path, relative to the root of the _workspace folder_, separated by `/`:

```javascript
"OtherFiles": [ "README.md", "docs/LICENCE.md" ]
```

An object with a `RelativeUri` member is read the same.

## 2.2.3.5 Importing a VB6 Project

A VB6 project (`.vbp`) is imported as the `RDCoreProject` of its folder ([`VbpProjectImporter`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Workspace.VbpProjectImporter.html)): the `.rdproj` is written next to the `.vbp`, which is read and left as it is. A `.vbp` is read as a module file is: in the encoding its byte-order mark names when it has one, as UTF-8 when its bytes are valid UTF-8 (a copy re-encoded without a byte-order mark), and otherwise in the environment's configured ANSI code page, as VB6 writes it ([**RD-VBAL §2.3.1.2** Session Services](rd-vbal.2.3.1.2.session-services.md)). An environment whose code page .NET has no encoding for cannot import it. Its keys are read up to its first `[section]`, the settings of add-ins.

|`.vbp` key|Becomes|
|---|---|
|`Name`|The project's `Name`.|
|`Module`, `Class`|A module: the file after the `;`.|
|`Form`|A module.|
|`UserControl`, `PropertyPage`, `UserDocument`|A module: a class module built on the class its designer block names.|
|`Designer`|A file of the project (`OtherFiles`), which is not compiled; the import says so. Its objects are in its binary `.dsx`, which the platform does not read.|
|`RelatedDoc`, `ResFile32`|A file of the project.|
|`Startup="Sub Main"`|The entry point of the `build` section, `"entryPoint": "Main"`. It names no module: a run finds it in the standard modules ([RDC30001](../diagnostics/rdc30001.md), [RDC30002](../diagnostics/rdc30002.md)). `(None)` names no startup object.|
|`Reference` (`*\G{GUID}#version#lcid#path#description`)|A reference to the library the platform ships with that GUID, at the version (written in hexadecimal: `2.a` is 2.10). `VBA`, the standard library, is no reference ([§2.2.3.1](#2231-rdcoreproject)): a `.vbp` line that references VBA's type library adds none.|
|`CondComp`|The project's `PrecompilerConstants` (`"DEBUG = 1 : TRACE = 0"`): `name = n` arguments separated by colons, spaces optional, each a name and a whole number from -32768 to 32767 with an optional sign. As vb6.exe does, a line with any other argument - a string, `&H10`, `True`, `1.5`, a name without a value, a colon at the end - is refused whole, and the import says so.|

A path is resolved against the `.vbp`'s folder first: `..\MyProj\Util.bas`, from `MyProj\MyProj.vbp`, is the project's own `Util.bas`, and `Sub\..\Util.bas` is too. The project's folders are those of the files it lists in its own folder.

A file outside the project's folder (`..\Shared\Util.bas`) is a module of this project, as in VB6, wherever it is on this machine: qualified by the project's name, and a copy of its own in each project that lists it. The project file lists it by its path relative to the project's folder (`../Shared/Util.bas`). Its folder, when it holds no `.rdproj`, is a _source folder_ of the workspace, not a project; a folder that holds one is a project of its own, and the file is a module of each project that lists it. A file at an absolute path is listed the same way, relative to the project's folder: a project file lists no absolute path, so a path that cannot be written relative to the project's folder (another drive) is not carried over. A `.vbp` lists any path, as in VB6. A `.rdworkspace` lists only folders directly under its own.

What cannot be carried over is skipped, and the import says what and why, in the language of the user interface:

|Skipped|Why|
|---|---|
|A reference to a library the platform has no description of|It cannot be resolved.|
|A reference to another project (`*\A`)|A project cannot reference another one yet.|
|A control (`Object`)|The platform hosts no ActiveX controls.|
|A file at an absolute path that cannot be written relative to the project's folder (another drive)|A project file lists no absolute path.|
|A startup object (`Startup`) other than `Sub Main`, such as a form|A project file does not say it yet.|
|A file on another machine (`\\host\share\Util.bas`), unless the project is on that share|Opening a project contacts no machine that its files name.|
|The project's type (`Type=Exe`, `OleDll`, `OleExe`, `Control`)|A project file does not say it yet: whether the project is run, or used by being referenced.|
|Conditional compilation arguments VB6 refuses|VB6 refuses the whole line.|

A folder that has a `.rdproj` already keeps what the `.vbp` does not describe ([`VbpImport.Into`](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Workspace.VbpImport.html)). The `.vbp` describes the project's name, references, modules and other files, their folders, and its conditional compilation arguments, which replace what the `.rdproj` says of them: a file the `.vbp` no longer lists is no longer the project's. A `Startup` of `Sub Main` gives the `build` section its entry point, unless the section already names one. The project file's settings files (`Configuration`), the document class of a module (`Super`, by its path), and the type library information of a reference (`TypeLibInfoPath`, by its name) are kept, so a client that keeps a `.vbp` and a `.rdproj` in step can import the `.vbp` again after each change. A `.rdproj` that cannot be read is replaced whole. The `.rdproj` the import writes records the `.vbp` it was made of (`SourceProject`).

`rdcore.importProject` imports a VB6 project in a client of the platform ([**RD-VBAL §2.0.2**](rd-vbal.2.0.2.client-server-capabilities.md#workspaceexecutecommand)). `rdc import <path>` does in command mode, without starting the platform: `<path>` is the `.vbp`, or a folder with one. It writes what was skipped as warnings. A folder that has a `.rdproj` already keeps it, unless `--force` is given. It exits with `1` when `<path>` is not found, or is a folder with no `.vbp` or several.

> [!NOTE]
> **Not implemented.** A VB6 project group (`.vbg`) is to be imported as a workspace file ([**RD-VBAL §2.2.2**](rd-vbal.2.2.2.workspacefile.md)).
