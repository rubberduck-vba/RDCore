# 6.1.2.5 FileSystem

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §6.1.2.5** FileSystem](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/bf77cb3b-1e75-4dad-b849-56d661ce1990).

The `FileSystem` module is represented in the language core by the interface
`IStdFileSystemModule`, and implemented by `RDCore.Runtime.StdLib.StdFileSystem`.

What a member does to the machine - a directory listed, a file copied or deleted, the current directory changed - goes through the session's
[IFileChannels](https://rubberduck-vba.github.io/RDCore.SDK/api/RDCore.SDK.Runtime.Abstract.Execution.IFileChannels.html), the one seam every file statement goes through
([**RD-VBAL §5.4.5**](rd-vbal.5.4.5.file-statements.md)): the channels know which files are open, which most of these members ask, and the seam is what
an administrator restricts and a test fakes. What the specification leaves to the implementation, and the errors it does not name, are **MS-VBA**'s,
recorded in Excel; where **MS-VBA** does other than the specification says, RD-VBA does what **MS-VBA** does, and the notes below say so.

## Current directory

MS-VBAL leaves the current directory a program starts in to the host: `CurDir` gives the path of an implementation-defined current drive
([**MS-VBAL §6.1.2.5.1.1** CurDir](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/8e82dffc-c920-4ed9-9960-cbd9b6613069)),
`Open` combines a relative path with the current drive and directory in an implementation-defined manner
([**MS-VBAL §5.4.5.1** Open Statement](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/29a62f38-5bf6-4e08-9dae-0094e377058b)), and the host maps file I/O to the
platform's storage (**MS-VBAL §2.7.3**). In RD-VBA:

- A session composed for a workspace starts in the workspace root, the folder of its `.rdproj`, when the workspace loads and each time the project is
  reloaded. A relative path in `Open`, `Dir` or `Kill` is a file of the workspace.
- A project that a `.rdworkspace` lists ([**RD-VBAL §2.2.2** WorkspaceFile](rd-vbal.2.2.2.workspacefile.md)) starts in the folder of that
  `.rdworkspace`, and goes back to it when it is reloaded. `App.Path` is still the folder of the project's own `.rdproj`.
- The current directory is the session's own. `ChDir` and `ChDrive` move it for that session alone: the environment host's process, and any other
  session it runs, stay where they are. `End` leaves it where the program put it, and `Shell` starts a program in it. A reset between runs
  ([**RD-VBAL §5.4.2.22** End Statement](rd-vbal.5.4.2.22.end-statement.md#reset-between-runs)) puts it back where the session started;
  if that folder has been removed, the directory stays where it is.
- `CurDir` gives the current directory as the system gives a process's. On Windows it is the path as given. On Linux and macOS it is the real path,
  each link on the way followed: on macOS, a workspace under `/var` is under `/private/var`.
- `RmDir` of the current directory raises error `75` on every platform, as **MS-VBA** does (recorded in Excel). The `FileSystem` module decides it,
  not the file system: on Linux and macOS a process may delete its own directory.
- The interactive shell started without a workspace runs in a temporary one, and its session stays in the folder the environment host was started in.

## Path separators

A path given to a file statement or a `FileSystem` member may separate its folders with `\` on every platform (RD-VBA addition). Where the file system's
separator is `/` (Linux, macOS), each `\` in the path is read as `/`: `Open "Data\in.txt"` opens `Data/in.txt` in the current directory. On Windows a path
is used as given. `CurDir` gives the path as the file system spells it, with `/` on Linux and macOS, and `Dir` gives names with no directory part.

When the current directory is deleted (by another program, or through a `FileSystemObject`), `CurDir` and a relative path given to a
file statement or a `FileSystem` member raise error `76` (RD-VBA addition). A full path still works.

> [!NOTE]
> On Linux and macOS, a file or folder whose name contains `\` cannot be reached through the VBA file functions.


## Wildcards

`Dir` matches `*` and `?` in the last part of a pattern as Windows does, on every platform and whatever the case of the names (recorded in MS-VBA).

|Pattern|Matches|
|---|---|
|`a?.txt`, `c??`|`a.txt` and `ab.txt`; `cd`: a `?` before a dot or at the end of a name may stand for no character|
|`a*.*`, `report.*`|a name with no extension too: `report.*` matches `report` and `report.txt`|
|`*.xls?`|names ending in `.xls` too, as well as in `.xlsx`|
|`*.?`, `*.??`, `*.???`|names whose extension is no longer than that, and names with none|
|`*.`, `a*.`|names with no extension; with `a*.`, those that start with `a`|
|`a.txt.`|`a.txt`: a pattern with no wildcard loses the dots at its end, unless a file has exactly that name (possible on Linux and macOS)|
|`*.txt.`, `a?.txt.`|`*.txt`, `a?.txt`: a pattern with a wildcard loses the dots at its end|
|`*..`|`*.`: where that leaves a `*` at the end (`*.*` apart), one dot stays|
|`...`|nothing|

`Kill` matches the same way, except that it first drops the dots at the end of a pattern: `Kill "*."` deletes every file, and `Kill "a*."` every file that starts
with `a` (recorded in MS-VBA). `DeleteFile`, `DeleteFolder`, `CopyFile`, `CopyFolder`, `MoveFile` and `MoveFolder` of a `FileSystemObject` match as
`Dir` does. So `Kill "report.*"` deletes `report` as well as `report.txt`, `Kill "*.xls?"` deletes the `.xls` files with the `.xlsx` ones, and
`Kill "*.???"` deletes the files with no extension too.

**RD-VBA differs from MS-VBA:** a pattern matches a file's own name, and its hidden 8.3 short name (`LONG~1.HTM`) is ignored. So `*.htm` does not match
`long.html`, nor `*.xls` `book.xlsx`, which **MS-VBA** on Windows finds by their short names, in `Dir`, `Kill` and `DeleteFile` alike. This is deliberate: a
`Kill` never deletes a file by a name the program can't see.

## 6.1.2.5.1 Public Functions

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §6.1.2.5.1** Public Functions](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/a7ed1298-8f98-41ac-a121-6349f4a3a152).

|§|Member|Notes|
|---|---|---|
|6.1.2.5.1.1|[CurDir/CurDir$](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/8e82dffc-c920-4ed9-9960-cbd9b6613069)|A drive is its first letter: error `68` for a letter that is no drive, `5` for a drive that is no letter. The format of a drive is implementation-defined: a letter, as on Windows - a file system that has none (Linux) has no drive a letter names.|
|6.1.2.5.1.2|[Dir](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/bebf1c39-de9f-4e6e-b25b-f05dbf77f091)|Names with no directory part, spelled as the file system spells them, matched whatever their case and given in the order of their upper-case spelling - the directory the pattern is in being found as the file system finds it, by its case on one whose names are (Linux) - `.` and `..` first, with `vbDirectory`, which matches files too. A hidden or a system file only with `vbHidden` or `vbSystem`. A pattern ending in a separator is what is in the directory; what matches nothing, a directory that does not exist included, is a zero-length `String`. With no pattern, the next match, then a zero-length `String`, then error `5`. As in **MS-VBA** (recorded in Excel), what a program renames or adds after the first name can still be found: the directory is read again at the second call, for what comes after that name. A pattern that matches `.` (`*`, `*.*`) reads it whole at the first call, and a directory that is gone by the second has no more names. **MS-VBA** also reads again further into a directory of many files, where a renamed file can come round again; RD-VBA does not. `End` and a reset between runs forget the search, so the next `Dir` with no pattern is error `5` (not measured in **MS-VBA**).|
|6.1.2.5.1.3|[EOF](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/6822235f-d1ca-4880-9a01-c311268ebdb8)|`Input`: `True` at the end of the file, or at its first byte 26 (Ctrl+Z) ([**RD-VBAL §5.4.5.1** Open Statement](rd-vbal.5.4.5.1.open-statement.md#the-end-of-an-input-file)). `Random` and `Binary`: `True` once the last `Get` could not read an entire record. Reading the last byte is not enough. A `Seek` statement makes it `False` again ([**RD-VBAL §5.4.5.3** Seek Statement](rd-vbal.5.4.5.3.seek-statement.md#eof-after-a-seek-statement)). Error `52` for a file number that is not open.|
|6.1.2.5.1.4|[FileAttr](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/a9b90423-b7ed-4d5e-850a-edd7e8e76cb3)|Only `ReturnType` `1`: `2`, the handle, is error `5` in 64-bit **MS-VBA**, and in RD-VBA, which has none to give; so is any other.|
|6.1.2.5.1.5|[FileDateTime](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/c2f27ce8-ae8e-4698-993d-c488df2535bd)|When it was last modified, a directory's too, in whole seconds: the fraction of a second is cut, not rounded, as in **MS-VBA** (recorded in Excel). So is the `DateLastModified` of a `Scripting` file (recorded too). Its `DateCreated` and `DateLastAccessed`, and a folder's three dates, are cut the same way (not measured in **MS-VBA**). Error `53` for what does not exist, `76` when the directory it would be in does not exist either, as on a drive that does not exist (`53` on a network share that does not exist; a path under a file is `53`, not measured in **MS-VBA**), `52` for a pattern. A `\` at the end of the path of a missing directory is `76`.|
|6.1.2.5.1.6|[FileLen](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/59ca6577-d781-4b83-b384-edca362726a4)|The length on the file system, not what a channel has written yet: `0` for a file open for `Output`, the length it had for one open for `Append`, and what was written for one open `Binary` - which is not what the specification says ("the size of the file immediately before it was opened"), but what **MS-VBA** gives. A directory's is `0`. Error `53`, `76`, `52` as `FileDateTime`, but `5` for a path under a file.|
|6.1.2.5.1.7|[FreeFile](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/1d34a82b-051a-4b36-9c9a-0d35819c2f08)|As MS-VBAL specifies.|
|6.1.2.5.1.8|[Loc](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/911ae09f-00f1-4e77-8f51-5cd5dbd761c6)|`Random`, `Binary`: the last record or byte read or written, `0` before either. Sequential, as **MS-VBA** counts it: `Input`, the bytes read divided by 128, plus 1 - the first block is read when the file is opened; `Output` and `Append`, the bytes written divided by 128.|
|6.1.2.5.1.9|[LOF](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/9094d070-3a35-44c2-a2ab-75497b8aa58b)|What has been written included.|
|6.1.2.5.1.10|[Seek](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/70ceea52-55ed-4ea4-a9e0-804586da69a6)|For `Append`, counted from where the appending began, as **MS-VBA** counts it: `1` once the file is opened.|


## 6.1.2.5.2 Public Subroutines

> [!NOTE]
> This section describes the implementation of [**MS-VBAL §6.1.2.5.2** Public Subroutines](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/edf27283-49d4-4aea-a681-721532898a66).

|§|Member|Notes|
|---|---|---|
|6.1.2.5.2.1|[ChDir](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/167a7437-6a7f-4b0a-919a-4bfeeea57622)|Error `76` for a directory that does not exist, or a zero-length `String`.|
|6.1.2.5.2.2|[ChDrive](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/43cb6c5a-3cff-442f-80ba-4817a19ccd4e)|Error `68` for a letter that is no drive.|
|6.1.2.5.2.3|[FileCopy](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/4f065ccf-ce8e-4ef9-afef-c5f133bdd768)|Replaces the destination. A source open for `Input` is copied - the specification says "if the Source file is currently open, an error occurs", which **MS-VBA** raises (`55`) for any other mode only; so it does for an open destination. Error `53` for a source that does not exist, `76` when its directory does not exist either, `52` for a pattern, `75` for a source or a destination that is a directory and for a read-only destination, the source itself included, `76` for a destination that is a zero-length `String` or whose directory does not exist, `70` for any other file copied onto itself. The copy of a read-only file is not read-only, nor hidden if the source was.|
|6.1.2.5.2.4|[Kill](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/56c9177f-946f-4545-8b22-b22d5c3828ad)|Not a directory, nor a hidden or a system file: `Kill "*"` leaves them. Error `53` when nothing matches, `55` when a match is open, `75` when one is read-only. A path whose last part is empty (`sub\`) or made only of dots and spaces (`...`, `. `) names no file: `Kill` raises `53` and deletes nothing, as **MS-VBA** does (recorded in Excel). The `DeleteFile` (`53`) and `DeleteFolder` (`76`) of a `FileSystemObject` delete nothing by such a path either, nor does `DeleteFolder` by `.` or `..`. **RD-VBA differs from MS-VBA:** `DeleteFile` raises `53` for a last part `.` or `..`, where **MS-VBA** does nothing, and for an empty path both raise those errors where **MS-VBA** raises `5`.|
|6.1.2.5.2.5|[MkDir](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/5c10bd46-1471-4785-9663-e20699c1207b)|Error `75` when a directory or a file of the name exists, `76` when the directory it would be in does not, or for a zero-length `String`.|
|6.1.2.5.2.6|[RmDir](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/da2d0043-0672-4783-ba76-ae823663d073)|Error `75` for the current directory and for one that holds a file or a directory, `76` for one that does not exist - a file, a pattern.|
|6.1.2.5.2.7|[SetAttr](https://learn.microsoft.com/en-us/openspecs/microsoft_general_purpose_programming_languages/ms-vbal/6ba633de-e14f-41f8-a301-32aad27e4bf7)|Exactly the attributes given: `vbReadOnly`, `vbHidden`, `vbSystem`, `vbArchive` - any other is error `5`. A file open for `Input` is given them - the specification says setting those of an open file is an error, which **MS-VBA** raises (`55`) for any other mode only. Error `53` for what does not exist, `52` for a pattern.|
| |`Reset`|Closes every open file. MS-VBAL has it as a statement ([**RD-VBAL §5.4.5.2** Close and Reset Statements](rd-vbal.5.4.5.2.close-and-reset-statements.md)). A procedure of the project named `Reset` that is in scope hides it.|
