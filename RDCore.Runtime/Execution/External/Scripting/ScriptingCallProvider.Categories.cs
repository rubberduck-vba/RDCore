using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;

namespace RDCore.Runtime.Execution.External.Scripting;

public sealed partial class ScriptingCallProvider
{
    private const ExecutionCategory Reads = ExecutionCategory.FileSystemRead;
    private const ExecutionCategory Writes = ExecutionCategory.FileSystemWrite;

    // what a member of the file system's classes reaches outside the program, by its class and its name, and "=" after it for an assignment. A member left
    // out reaches nothing: a path worked out from a path's text, an object that only names a file, a folder or a drive (a folder's Files, its
    // ParentFolder), a text stream once it is open, a dictionary. A collection is a view of its folder, which its Count, Item and enumeration read.
    private static readonly Dictionary<string, ExecutionCategory> Categories = new(
    [
        new($"{FileSystemClass}.DriveExists", Reads),
        new($"{FileSystemClass}.FileExists", Reads),
        new($"{FileSystemClass}.FolderExists", Reads),
        new($"{FileSystemClass}.GetDrive", Reads),
        new($"{FileSystemClass}.GetFile", Reads),
        new($"{FileSystemClass}.GetFolder", Reads),
        new($"{FileSystemClass}.GetSpecialFolder", Reads),
        new($"{FileSystemClass}.GetFileVersion", Reads),
        new($"{FileSystemClass}.DeleteFile", Writes),
        new($"{FileSystemClass}.DeleteFolder", Writes),
        new($"{FileSystemClass}.MoveFile", Writes),
        new($"{FileSystemClass}.MoveFolder", Writes),
        new($"{FileSystemClass}.CopyFile", Writes),
        new($"{FileSystemClass}.CopyFolder", Writes),
        new($"{FileSystemClass}.CreateFolder", Writes),
        new($"{FileSystemClass}.CreateTextFile", Writes),
        new($"{FileSystemClass}.OpenTextFile", Writes),
        .. EntryCategories(FileClass),
        .. EntryCategories(FolderClass),
        new($"{FileClass}.OpenAsTextStream", Writes),
        new($"{FolderClass}.CreateTextFile", Writes),
        new($"{DriveClass}.ShareName", Reads),
        new($"{DriveClass}.DriveType", Reads),
        new($"{DriveClass}.AvailableSpace", Reads),
        new($"{DriveClass}.FreeSpace", Reads),
        new($"{DriveClass}.TotalSize", Reads),
        new($"{DriveClass}.VolumeName", Reads),
        new($"{DriveClass}.VolumeName=", Writes),
        new($"{DriveClass}.FileSystem", Reads),
        new($"{DriveClass}.SerialNumber", Reads),
        new($"{DriveClass}.IsReady", Reads),
        .. CollectionCategories(FilesClass),
        .. CollectionCategories(FoldersClass),
        .. CollectionCategories(DrivesClass),
        new($"{FoldersClass}.Add", Writes),
    ],
    StringComparer.OrdinalIgnoreCase);

    // what a file's or a folder's members reach: its attributes, dates, size and type are read from the disk, and changing them, its name, or where it
    // is, writes.
    private static IEnumerable<KeyValuePair<string, ExecutionCategory>> EntryCategories(string entry)
        => [
            new($"{entry}.Attributes", Reads), new($"{entry}.DateCreated", Reads), new($"{entry}.DateLastModified", Reads),
            new($"{entry}.DateLastAccessed", Reads), new($"{entry}.Size", Reads), new($"{entry}.Type", Reads),
            new($"{entry}.Attributes=", Writes), new($"{entry}.Name=", Writes),
            new($"{entry}.Delete", Writes), new($"{entry}.Copy", Writes), new($"{entry}.Move", Writes),
        ];

    private static IEnumerable<KeyValuePair<string, ExecutionCategory>> CollectionCategories(string collection)
        => [new($"{collection}.Count", Reads), new($"{collection}.Item", Reads), new($"{collection}._NewEnum", Reads)];

    // OpenTextFile and OpenAsTextStream read a file, or write one: decided by the mode a call opens it in, and by whether it may create it.
    private static bool OpensAText(string key)
        => key.Equals($"{FileSystemClass}.OpenTextFile", StringComparison.OrdinalIgnoreCase)
            || key.Equals($"{FileClass}.OpenAsTextStream", StringComparison.OrdinalIgnoreCase);

    // the members that return a collection and take no arguments: those a late-bound call gives go to the collection's Item (Answered).
    private static readonly Dictionary<string, string> Collections = new(StringComparer.OrdinalIgnoreCase)
    {
        [$"{FileSystemClass}.Drives"] = DrivesClass,
        [$"{FolderClass}.Files"] = FilesClass,
        [$"{FolderClass}.SubFolders"] = FoldersClass,
    };

    /// <inheritdoc/>
    public ExecutionCategory CategoryOf(ExternalCallRequest request)
        => KeyOf(request) is { } key ? Categories.GetValueOrDefault(key, ExecutionCategory.Workspace) : ExecutionCategory.Workspace;

    // a text opened for reading, that it may not create, is read; any other is written. A call whose arguments cannot be read is as one that writes.
    /// <inheritdoc/>
    public ExecutionCategory CategoryOf(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        if (KeyOf(request) is not { } key || !(OpensAText(key) || Collections.ContainsKey(key))
            || Bind(request, ObjectOf(request)!.Value.Handle, resolver) is not { Failure: null } call)
        {
            return CategoryOf(request);
        }

        if (Collections.TryGetValue(key, out var collection))
        {
            return Array.Exists(call.Arguments, argument => argument is not null) ? Categories[$"{collection}.Item"] : ExecutionCategory.Workspace;
        }

        var given = new Coerced(session, call);
        var opensAFile = key.StartsWith(FileSystemClass, StringComparison.OrdinalIgnoreCase);
        var reads = given.Number(opensAFile ? 1 : 0, ScriptingFileSystem.ForReading) == ScriptingFileSystem.ForReading && !(opensAFile && given.Flag(2, false));
        return reads && given.Failure is null ? Reads : Writes;
    }

    // a member is the object's, whatever class it is called through: each call is decided by the object it is made on, which the member alone does not say.
    /// <inheritdoc/>
    public bool CategoryDependsOnArguments(VBTypeMemberSymbol member) => true;

    // the class of the object a call is made on and the name of the member it reaches (Bind), as the categories are keyed: an assignment's with "=" after
    // it. None for a call that makes an object, and for one on a dictionary or a text stream, whose members reach nothing.
    private string? KeyOf(ExternalCallRequest request)
    {
        if (request.IsCreation || request.Obtains is not null || ObjectOf(request) is not { Handle: var handle }
            || ClassNameOf(handle) is not { } className
            || !LibrarySymbolReader.TryParseExternalTarget(request.Member.GetProperty(SymbolProperties.ExternalTarget), out var target))
        {
            return null;
        }

        var key = $"{className}.{NameOf(target.Member, handle)}";
        return target.Kind is MemberKind.PropertyLet or MemberKind.PropertySet ? key + "=" : key;
    }

    private static string? ClassNameOf(object handle) => handle switch
    {
        ScriptingFileSystem => FileSystemClass,
        ScriptingFile => FileClass,
        ScriptingFolder => FolderClass,
        ScriptingDrive => DriveClass,
        ScriptingFileCollection => FilesClass,
        ScriptingFolderCollection => FoldersClass,
        ScriptingDriveCollection => DrivesClass,
        _ => null,
    };
}
