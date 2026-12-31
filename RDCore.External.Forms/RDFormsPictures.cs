using RDCore.External.Automation;
using RDCore.Forms.Model;

namespace RDCore.External.Forms.RDForms;

// the pictures of the program's that the properties of a form's components hold. RDForms holds a picture as the bytes of its file; the program's picture is
// held too, so that reading the property gives the program its own picture back (`Picture1.Picture Is p`), and the session holds the picture until the property
// lets go of it: another picture, Nothing, or the form's end. An item of a component holds its own the same way, until it is removed. Used on the UI thread only.
internal sealed class RDFormsPictures
{
    private const int TypeMismatch = unchecked((int)0x80020005);

    private const int NotImplemented = unchecked((int)0x80004001);

    // an item holds one picture, whichever of the control's members or its own the program gives it with (List1.ItemIcon(0), List1.Items(0).Icon).
    private const string OfItem = "";

    // by a component and its property, or by the identity of an item.
    private readonly Dictionary<(object Owner, string Property), Held> _held = [];

    // a picture of the program's, and the times it was given to the property: what the session is told when the property lets go of it.
    // `Component` is the one that has the property, or the item.
    private sealed record class Held(ComponentInstance Component, SessionObjectReference Picture, byte[] Bytes, int Crossings);

    public static bool IsPicture(PropertyDefinition property) => property.ValueType == typeof(byte[]);

    // a value a window's member or an item's takes or gives that is a picture: a list's ItemIcon(i), an item's Icon.
    public static bool IsPicture(MethodParameter? value) => value is { TypeName: "Picture" };

    // what a picture is given for what the program assigns: the bytes of a picture of the program's, and none for Nothing or for an empty picture
    // (LoadPicture()). Anything else is a type mismatch (13).
    public static byte[]? BytesOf(object? value) => value switch
    {
        _ when value is null || RDFormsValues.IsNothing(value) => null,
        SessionObjectReference { Picture: { } picture } => picture.Bytes.Length == 0 ? null : picture.Bytes,
        _ => throw new AutomationException(TypeMismatch, "Only a picture, or Nothing, can be given to a picture."),
    };

    // an item was given what the program assigned to its picture.
    public void HoldItem(ComponentInstance component, ComponentItem item, object? value, byte[]? bytes)
        => Hold((item.Identity, OfItem), component, value, bytes);

    // an item's picture, as the program reads it: its own, while the item has what it was given; Nothing for none. One the item has from the form's file is not
    // given to a program, as a picture property's is not.
    public object ItemPictureOf(ComponentItem item, byte[]? stored, string member)
        => stored is null ? RDFormsValues.Nothing
            : _held.TryGetValue((item.Identity, OfItem), out var held) && ReferenceEquals(held.Bytes, stored) ? held.Picture
            : throw new AutomationException(NotImplemented, $"{member}: a picture of the form's file cannot be given to a program.");

    // an item is gone, and what the program held of it.
    public void LetGo(ComponentItem item) => Release((item.Identity, OfItem));

    // what a picture property takes for what the program assigns (BytesOf).
    public byte[]? Assign(ComponentInstance component, PropertyDefinition property, object? value)
    {
        var bytes = BytesOf(value);
        Hold((component, property.Name), component, value, bytes);
        return bytes;
    }

    private void Hold((object, string) key, ComponentInstance component, object? value, byte[]? bytes)
    {
        if (value is not SessionObjectReference reference)
        {
            Release(key);
        }
        else if (_held.TryGetValue(key, out var held) && held.Picture.SessionObject == reference.SessionObject)
        {
            _held[key] = held with { Bytes = bytes ?? [], Crossings = held.Crossings + 1 };
        }
        else
        {
            Release(key);
            _held[key] = new Held(component, reference, bytes ?? [], 1);
        }
    }

    // the program's own picture, while the property holds what it was given; null when the property was given none, or holds a picture of its designer's.
    public SessionObjectReference? PictureOf(ComponentInstance component, PropertyDefinition property, byte[]? stored)
        => _held.TryGetValue((component, property.Name), out var held) && (ReferenceEquals(held.Bytes, stored) || held.Bytes.Length == 0 && stored is null)
            ? held.Picture
            : null;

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
            held.Picture.Host.Release(held.Picture.SessionObject, held.Crossings);
        }
    }
}
