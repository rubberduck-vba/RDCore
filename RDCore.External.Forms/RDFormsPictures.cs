using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.SDK.Runtime.Stdole;
using System.Globalization;

namespace RDCore.External.Forms.RDForms;

// the pictures that the properties of a form's components hold. RDForms holds a picture as the bytes of its file, and a program is given an object for it: the
// program's own picture, when it gave it (`Picture1.Picture Is p`), which the session holds until the property lets go of it (another picture, Nothing, or the
// form's end), or a picture of the host's own (RDFormsPicture) for one of the form's file, and for none on a VB6 form. An item of a component holds its own
// the same way, until it is removed. Used on the UI thread only.
internal sealed class RDFormsPictures
{
    private const int TypeMismatch = unchecked((int)0x80020005);

    // an item holds one picture, whichever of the control's members or its own the program gives it with (List1.ItemIcon(0), List1.Items(0).Icon).
    private const string OfItem = "";

    // by a component and its property, or by the identity of an item.
    private readonly Dictionary<(object Owner, string Property), Held> _held = [];

    // a picture, the bytes it was held for, and, of the program's, the times it was given to the property: what the session is told when the property lets go
    // of it. `Component` is the one that has the property, or the item.
    private sealed record class Held(ComponentInstance Component, object Picture, byte[] Bytes, int Crossings);

    public static bool IsPicture(PropertyDefinition property) => property.ValueType == typeof(byte[]);

    // a value a window's member or an item's takes or gives that is a picture: a list's ItemIcon(i), an item's Icon.
    public static bool IsPicture(MethodParameter? value) => value is { TypeName: "Picture" };

    // what a picture is given for what the program assigns: the bytes of a picture, and none for Nothing or for an empty picture (LoadPicture()). Anything else
    // is a type mismatch (13).
    public static byte[]? BytesOf(object? value) => value switch
    {
        _ when value is null || RDFormsValues.IsNothing(value) => null,
        SessionObjectReference { Picture: { } picture } => picture.Bytes.Length == 0 ? null : picture.Bytes,
        RDFormsPicture picture => picture.Bytes.Length == 0 ? null : picture.Bytes,
        _ => throw new AutomationException(TypeMismatch, "Only a picture, or Nothing, can be given to a picture."),
    };

    // an item was given what the program assigned to its picture.
    public void HoldItem(ComponentInstance component, ComponentItem item, object? value, byte[]? bytes)
        => Hold((item.Identity, OfItem), component, value, bytes);

    // an item's picture, as the program reads it: its own, while the item has what it was given; Nothing for none.
    public object ItemPictureOf(ComponentInstance component, ComponentItem item, byte[]? stored)
        => stored is null ? RDFormsValues.Nothing : Read((item.Identity, OfItem), component, stored, hasEmpty: false);

    // an item is gone, and what the program held of it.
    public void LetGo(ComponentItem item) => Release((item.Identity, OfItem));

    // assigns a picture property what the program gave (BytesOf). It is held before `assign` runs, since a handler of the assignment reads it back (a
    // PictureBox's Change); where the form refuses it, the one held before is held again.
    public void Assign(ComponentInstance component, PropertyDefinition property, object? value, Action<byte[]?> assign)
    {
        var bytes = BytesOf(value);
        (object, string) key = (component, property.Name);
        _ = _held.Remove(key, out var before);
        Hold(key, component, value, bytes);
        var refused = false;
        try
        {
            assign(bytes);
        }
        catch (FormErrorException)
        {
            refused = true;
            Release(key);
            if (before is not null)
            {
                _held[key] = before;
            }

            throw;
        }
        finally
        {
            // after any other exception too: nothing else would tell the session of the one before.
            if (!refused && before is not null)
            {
                Tell(before);
            }
        }
    }

    private void Hold((object, string) key, ComponentInstance component, object? value, byte[]? bytes)
    {
        if (value is RDFormsPicture picture)
        {
            Release(key);
            _held[key] = new Held(component, picture, picture.Bytes, 0);
        }
        else if (value is not SessionObjectReference reference)
        {
            Release(key);
        }
        else if (_held.TryGetValue(key, out var held) && held.Picture is SessionObjectReference current && current.SessionObject == reference.SessionObject)
        {
            _held[key] = held with { Bytes = bytes ?? [], Crossings = held.Crossings + 1 };
        }
        else
        {
            Release(key);
            _held[key] = new Held(component, reference, bytes ?? [], 1);
        }
    }

    // a property's picture, as the program reads it. `hasEmpty` says that a property that holds none reads an empty picture, as on a VB6 form, and not Nothing.
    public object PictureOf(ComponentInstance component, PropertyDefinition property, byte[]? stored, bool hasEmpty)
        => Read((component, property.Name), component, stored, hasEmpty);

    // the same object for as long as the property holds the same bytes: the one it was given, or else one made here.
    private object Read((object, string) key, ComponentInstance component, byte[]? stored, bool hasEmpty)
    {
        if (_held.TryGetValue(key, out var held) && (ReferenceEquals(held.Bytes, stored) || held.Bytes.Length == 0 && stored is null))
        {
            return held.Picture;
        }

        if (stored is null && !hasEmpty)
        {
            return RDFormsValues.Nothing;
        }

        Release(key);
        var made = new RDFormsPicture(stored ?? []);
        _held[key] = new Held(component, made, made.Bytes, 0);
        return made;
    }

    // a component was removed from the form: its pictures and its items' are let go of.
    public void Forget(ComponentInstance removed)
    {
        foreach (var key in _held.Where(held => ReferenceEquals(held.Value.Component, removed)).Select(held => held.Key).ToList())
        {
            Release(key);
        }
    }

    // the form ends: every picture its components and their items hold is let go of.
    public void ReleaseAll()
    {
        foreach (var key in _held.Keys.ToList())
        {
            Release(key);
        }
    }

    private void Release((object, string) key)
    {
        if (_held.Remove(key, out var held))
        {
            Tell(held);
        }
    }

    // the session is told of a picture of the program's that was let go of; one of the host's own is the collector's.
    private static void Tell(Held held)
    {
        if (held.Picture is SessionObjectReference program)
        {
            program.Host.Release(program.SessionObject, held.Crossings);
        }
    }
}

// a picture that the program did not make, as it has it: a stdole.StdPicture of the form host's, as a control's font is a StdFont (RDFormsFont). It outlives
// its form, as VB6's does (measured), and touches no window: its members are answered on the thread that calls them, and it never calls the session.
internal sealed class RDFormsPicture(byte[] bytes)
{
    private const int UnknownName = unchecked((int)0x80020006);
    private const int BadParameterCount = unchecked((int)0x8002000E);
    private const int VisualBasicError = unchecked((int)0x800A0000);
    private const int InvalidPicture = VisualBasicError | 481;

    // what MS-VBA raises for hPal on a picture with no palette (E_FAIL).
    private const int Failed = unchecked((int)0x80004005);

    // the session's own pictures count their handles from 1: these start far from them, so that two pictures never read one Handle.
    private static int _lastHandle = 0x3FFFFFFF;

    // null for bytes that are not a picture, which a member of it says (481); the picture itself can still be given from one control to another.
    private readonly Lazy<StdPictureObject?> _picture = new(() => PictureFrom(bytes));

    // the array the model holds, not a copy; empty for the empty picture.
    public byte[] Bytes { get; } = bytes;

    // what a server's side, or SavePicture, is given of the picture.
    public SessionPicture Content => new(Bytes, _picture.Value?.Image?.Width ?? 0, _picture.Value?.Image?.Height ?? 0, IsNew: false);

    private static StdPictureObject? PictureFrom(byte[] bytes)
        => bytes.Length == 0 ? StdPictureObject.CreateEmpty()
            : StdPictureObject.TryLoad(bytes, 0, 0, NextHandle, out var picture) is StdPictureLoadFailure.None ? picture
            : null;

    private static int NextHandle() => Interlocked.Increment(ref _lastHandle);

    // Handle (the default member), Type, Width, Height and hPal.
    public object? Invoke(string member, AutomationInvocation invocation, object?[] arguments, CultureInfo culture)
    {
        var name = member is "_Default" or RDFormsArrayMembers.DefaultMember ? "Handle" : member;
        var assigns = invocation is AutomationInvocation.Let or AutomationInvocation.Set;
        if (assigns ? arguments.Length != 1 : arguments.Length != 0)
        {
            throw new AutomationException(BadParameterCount, $"Picture.{name} takes {(assigns ? "one value" : "no argument")}.");
        }

        var picture = _picture.Value ?? throw new AutomationException(InvalidPicture, "Invalid picture");
        if (assigns)
        {
            if (!name.Equals("hPal", StringComparison.OrdinalIgnoreCase))
            {
                throw new AutomationException(UnknownName, $"Picture has no member named {member} that is assigned.");
            }

            picture.Palette = picture.HasPalette ? (int)RDFormsValues.LetCoerced(arguments[0], typeof(int), culture)! : throw NoPalette();
            return null;
        }

        return name.ToUpperInvariant() switch
        {
            // each value keeps its type: Type is an Integer, the others are Longs.
            "HANDLE" => (object)picture.Handle,
            "TYPE" => picture.Type,
            "WIDTH" => picture.Width,
            "HEIGHT" => picture.Height,
            "HPAL" => picture.HasPalette ? picture.Palette : throw NoPalette(),
            _ => throw new AutomationException(UnknownName, $"Picture has no member named {member}."),
        };
    }

    private static AutomationException NoPalette() => new(Failed, "Method 'hPal' of object 'Picture' failed");
}
