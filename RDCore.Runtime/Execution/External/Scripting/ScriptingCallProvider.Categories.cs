using RDCore.Runtime.Execution.External.Automation;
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

    /// <inheritdoc/>
    public ExecutionCategory CategoryOf(ExternalCallRequest request)
        => request.IsCreation || request.Obtains is not null || KeyOf(request.Member) is not { } key ? ExecutionCategory.Workspace
            : Categories.GetValueOrDefault(key, ExecutionCategory.Workspace);

    // a text opened for reading, that it may not create, is read; any other is written. A call whose arguments cannot be read is as one that writes.
    /// <inheritdoc/>
    public ExecutionCategory CategoryOf(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        if (KeyOf(request.Member) is not { } key || !OpensAText(key) || ObjectOf(request) is not { } called
            || Bind(request, called.Handle, resolver) is not { Failure: null } call)
        {
            return CategoryOf(request);
        }

        var given = new Coerced(session, call);
        var opensAFile = key.StartsWith(FileSystemClass, StringComparison.OrdinalIgnoreCase);
        var reads = given.Number(opensAFile ? 1 : 0, ScriptingFileSystem.ForReading) == ScriptingFileSystem.ForReading && !(opensAFile && given.Flag(2, false));
        return reads && given.Failure is null ? Reads : Writes;
    }

    /// <inheritdoc/>
    public bool CategoryDependsOnArguments(VBTypeMemberSymbol member) => KeyOf(member) is { } key && OpensAText(key);

    // the class and the name of the member a call reaches, as the categories are keyed: an assignment's with "=" after it. Bound late, the enumeration
    // member is _NewEnum, and the default member is a collection's Item, a file's, a folder's and a drive's Path.
    private static string? KeyOf(VBTypeMemberSymbol member)
    {
        if (!LibrarySymbolReader.TryParseExternalTarget(member.GetProperty(SymbolProperties.ExternalTarget), out var target))
        {
            return null;
        }

        var name = target.Member switch
        {
            LateBinding.EnumerationMemberName => "_NewEnum",
            LateBinding.DefaultMemberName => target.Owner is FilesClass or FoldersClass or DrivesClass ? "Item" : "Path",
            var named => named,
        };

        return target.Kind is MemberKind.PropertyLet or MemberKind.PropertySet ? $"{target.Owner}.{name}=" : $"{target.Owner}.{name}";
    }
}
