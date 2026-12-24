using System.Text.Json.Serialization;

namespace RDCore.External.Protocol;

/// <summary>
/// How a value is passed to a native function, or returned by one: the native type it is, which is what the function is called with.
/// </summary>
public enum NativeSlot
{
    /// <summary>Nothing: what a <c>Sub</c> returns.</summary>
    Void,

    /// <summary>8 bits: a <c>Byte</c>.</summary>
    Byte,

    /// <summary>16 bits: an <c>Integer</c>, or a <c>Boolean</c> as a <c>VARIANT_BOOL</c>.</summary>
    Int16,

    /// <summary>32 bits: a <c>Long</c>.</summary>
    Int32,

    /// <summary>64 bits: a <c>LongLong</c>, or a <c>Currency</c> as its scaled integer.</summary>
    Int64,

    /// <summary>
    /// A pointer: the address of what is passed, or a null one for <c>vbNullString</c> and <c>Nothing</c>.
    /// </summary>
    Pointer,

    /// <summary>A 32-bit float: a <c>Single</c>.</summary>
    Single,

    /// <summary>A 64-bit float: a <c>Double</c>, or a <c>Date</c> as its serial number.</summary>
    Double,

    /// <summary>A pointer to a null-terminated copy of a string in the ANSI code page: a <c>ByVal String</c>, which the function may write into.</summary>
    AnsiBuffer,

    /// <summary>A <c>BSTR</c> of ANSI characters: what a <c>ByRef String</c> points to, and what a function declared to return a <c>String</c> returns.</summary>
    AnsiBstr,

    /// <summary>A <c>VARIANT</c>.</summary>
    Variant,

    /// <summary>A fixed number of ANSI bytes, inline: a fixed-length <c>String</c> field of a record.</summary>
    AnsiFixed,

    /// <summary>The address of a record laid out as <see cref="NativeArgument.Record"/> says: a user-defined type.</summary>
    Record,

    /// <summary>
    /// The address of a <c>VARIANT</c> given as its bytes: what a <c>Variant</c> given to an <c>As Any</c> parameter is. The argument's value has the 16 bytes
    /// a value is in as its <see cref="ExternalValue.Bytes"/>, and the characters of a <c>String</c> as its <see cref="ExternalValue.Text"/>, whose pointer
    /// in the bytes the host makes. What the function left is told the same way, and as a value with no bytes when it is what was given.
    /// </summary>
    VariantImage,
}

/// <summary>
/// A record a native function is given the address of: the copy of a user-defined type that MS-VBA passes, laid out and filled in by the runtime.
/// </summary>
public sealed record class NativeRecord
{
    /// <summary>
    /// The size of the record, in bytes, padding included.
    /// </summary>
    public int Size { get; init; }

    /// <summary>
    /// Every field the record holds a value in, at the offset it is at: a field of a nested record, and an element of an array inline, is a field of its own.
    /// Fields of one slot and length, evenly spaced (the elements of an array), are one run.
    /// </summary>
    public NativeField[] Fields { get; init; } = [];

    /// <summary>
    /// The value each field holds, in the order of <see cref="Fields"/>, a run counting as its <see cref="NativeField.Count"/> fields: an array, or
    /// <see cref="ExternalValueKind.Empty"/> when no field crosses as a value (<see cref="ExternalValues.FieldsToWire"/>). A run that crosses as its memory
    /// (<see cref="NativeField.AsBytes"/>) counts as none: its bytes are the value's <see cref="ExternalValue.Bytes"/>.
    /// </summary>
    public ExternalValue Values { get; init; } = ExternalValue.Empty;
}

/// <summary>
/// A field of a <see cref="NativeRecord"/>.
/// </summary>
public sealed record class NativeField
{
    /// <summary>
    /// How many bytes from the start of the record the field begins at.
    /// </summary>
    public int Offset { get; init; }

    /// <summary>
    /// What the field is: a number, a pointer, a <see cref="NativeSlot.AnsiBstr"/> pointer, an <see cref="NativeSlot.AnsiFixed"/> run of bytes or a
    /// <see cref="NativeSlot.Variant"/>, inline.
    /// </summary>
    public NativeSlot Slot { get; init; }

    /// <summary>
    /// The number of bytes of an <see cref="NativeSlot.AnsiFixed"/> field.
    /// </summary>
    public int Length { get; init; }

    /// <summary>
    /// How many fields the field is: 1, or a run of fields of its slot and length, each <see cref="Stride"/> bytes after the one before.
    /// </summary>
    public int Count { get; init; } = 1;

    /// <summary>
    /// How many bytes apart the fields of a run are; 0 for a single field.
    /// </summary>
    public int Stride { get; init; }

    /// <summary>
    /// Whether the run crosses as its memory: the <see cref="Count"/> numbers of its slot side by side, little-endian, <see cref="Stride"/> being the
    /// width of one, in the record's <see cref="ExternalValue.Bytes"/> in the order of its runs, and no value each. Only a run of a number of a fixed
    /// width (not a <see cref="NativeSlot.Pointer"/>) crosses so.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AsBytes { get; init; }
}

/// <summary>
/// Whether the function a <c>Declare</c> names was found.
/// </summary>
public enum NativeLookup
{
    /// <summary>It was found, and called.</summary>
    Found,

    /// <summary>The library is not there: error 53, "File not found".</summary>
    NoLibrary,

    /// <summary>
    /// The world the program runs in reaches no native library at all (<c>rdc bench</c>, an analysis): error 53 too, with a message that says why.
    /// </summary>
    NoOutsideWorld,

    /// <summary>The library has no such function: error 453, "Can't find DLL entry point".</summary>
    NoEntryPoint,

    /// <summary>The function takes, or returns, a type that the platform the external host runs on has no native form of.</summary>
    Unsupported,
}

/// <summary>
/// An argument of a native call.
/// </summary>
public sealed record class NativeArgument
{
    /// <summary>
    /// What it is passed as.
    /// </summary>
    public NativeSlot Slot { get; init; }

    /// <summary>
    /// Whether the function is given the address of the value rather than the value. An <see cref="NativeSlot.AnsiBuffer"/> is an address already, and an
    /// <see cref="NativeSlot.AnsiBstr"/> is always passed by its address.
    /// </summary>
    public bool ByReference { get; init; }

    /// <summary>
    /// The value: a number of the slot's type, a string, the neutral value of a <c>VARIANT</c>, or the bytes of one (<see cref="NativeSlot.VariantImage"/>).
    /// </summary>
    public ExternalValue Value { get; init; } = ExternalValue.Empty;

    /// <summary>
    /// Whether what the function leaves in the argument is to be told: the argument is a variable, which takes it. What a record's fields were left holding
    /// is told as <see cref="NativeRecord.Values"/> tells them, and what its runs that cross as their memory were left holding as its
    /// <see cref="ExternalValue.Bytes"/>.
    /// </summary>
    public bool WritesBack { get; init; }

    /// <summary>
    /// The record a <see cref="NativeSlot.Record"/> argument is the address of.
    /// </summary>
    public NativeRecord? Record { get; init; }

    /// <summary>
    /// How many bytes into the <see cref="Record"/> the address the function is given is: <c>0</c> for a record, the offset of the element for the data of
    /// an array one of whose elements is the argument.
    /// </summary>
    public int Offset { get; init; }

    /// <summary>
    /// The index of an earlier argument whose <see cref="Record"/> this one is the address of a place in, <see cref="Offset"/> bytes into it: the two
    /// are one block of memory, as two elements of one array or two fields of one record are places in one variable's data. <see langword="null"/> for an
    /// argument that is a place of its own.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RecordOf { get; init; }
}

/// <summary>
/// Request for <see cref="ExternalProtocol.NativeCall"/>: calls a function of a native library.
/// </summary>
public sealed record class NativeCallParams
{
    /// <summary>The <c>Lib</c> string.</summary>
    public string Library { get; init; } = string.Empty;

    /// <summary>The <c>Alias</c> string, or the name of the procedure when there is none.</summary>
    public string EntryPoint { get; init; } = string.Empty;

    /// <summary>What the function returns.</summary>
    public NativeSlot Returns { get; init; }

    /// <summary>The arguments, in the order of the function's parameters.</summary>
    public NativeArgument[] Arguments { get; init; } = [];

    /// <summary>The ANSI code page a string is passed in.</summary>
    public int AnsiCodePage { get; init; }
}

/// <summary>
/// Response for <see cref="ExternalProtocol.NativeCall"/>.
/// </summary>
public sealed record class NativeCallResult : ExternalResult
{
    /// <summary>Whether the function was found, and called.</summary>
    public NativeLookup Lookup { get; init; }

    /// <summary>What it returned.</summary>
    public ExternalValue Returned { get; init; } = ExternalValue.Empty;

    /// <summary>What it left in each argument that writes back; an <c>Empty</c> for any other.</summary>
    public ExternalValue[] Written { get; init; } = [];

    /// <summary>The system error code it left: <c>Err.LastDllError</c>.</summary>
    public int LastDllError { get; init; }
}
