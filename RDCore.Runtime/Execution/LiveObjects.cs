using RDCore.SDK.Model.Values.Runtime;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The table of a session's live objects: one entry for each, which the session's object lifetime manager (<see cref="SessionObjects"/>) counts the holders
/// of the object in, and its symbols (<see cref="SessionSymbols"/>) keep the object's instance in. An entry is in the table for as long as either uses it.
/// </summary>
/// <remarks>
/// The entries used last are kept in front of the dictionary, two for each value of the low bits of an identity. Identities are given in sequence, so
/// sixteen objects made one after the other never take each other's place, and two objects a program goes back and forth between are both there, whatever
/// their identities.
/// </remarks>
internal sealed class LiveObjects
{
    // how many places there are in front, each of two entries: a power of two.
    private const int Places = 16;

    private readonly Dictionary<VBRuntimeObjectId, ObjectHolders> _entries = [];

    // the entry a place was given last, and, Places further, the one it had before.
    private readonly ObjectHolders?[] _near = new ObjectHolders?[2 * Places];

    // the entry removed last, which holds nothing: the next object's (Add). An indexed list is not kept.
    private ObjectHolders? _spare;

    /// <summary>
    /// How many objects the session counts the references of.
    /// </summary>
    public int CountedObjects => _entries.Values.Count(entry => entry.IsCounted);

    /// <summary>
    /// The instance of each object that has one. An object can be destroyed while they are enumerated, and none can be made.
    /// </summary>
    public IEnumerable<ObjectInstance> Instances
    {
        get
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.Instance is { } instance)
                {
                    yield return instance;
                }
            }
        }
    }

    private static int PlaceOf(VBRuntimeObjectId id) => (int)(id.Identity & (Places - 1));

    /// <summary>
    /// Adds an entry for an object that has none.
    /// </summary>
    /// <param name="id">The object's identity.</param>
    /// <returns>The entry, with no instance and no holder, and not counted.</returns>
    public ObjectHolders Add(VBRuntimeObjectId id)
    {
        var entry = _spare ?? new ObjectHolders();
        _spare = null;
        entry.Object = id;
        _entries.Add(id, entry);
        KeepNear(PlaceOf(id), entry);
        return entry;
    }

    /// <summary>
    /// Finds the entry of an object.
    /// </summary>
    /// <param name="id">The object's identity.</param>
    /// <param name="entry">The entry.</param>
    /// <returns><see langword="false"/> when the object has none.</returns>
    public bool TryGet(VBRuntimeObjectId id, [NotNullWhen(true)] out ObjectHolders? entry)
    {
        var place = PlaceOf(id);
        entry = _near[place];
        if (entry is not null && entry.Object.Equals(id))
        {
            return true;
        }

        entry = _near[place + Places];
        if (entry is not null && entry.Object.Equals(id))
        {
            return true;
        }

        if (!_entries.TryGetValue(id, out entry))
        {
            return false;
        }

        KeepNear(place, entry);
        return true;
    }

    private void KeepNear(int place, ObjectHolders entry)
    {
        if (_near[place] is { } before)
        {
            _near[place + Places] = before;
        }

        _near[place] = entry;
    }

    /// <summary>
    /// Removes <paramref name="entry"/> once its object is not counted and has no instance; an entry still used is left as it is.
    /// </summary>
    /// <param name="entry">An entry of the table.</param>
    public void RemoveIfUnused(ObjectHolders entry)
    {
        if (entry.IsCounted || entry.Instance is not null)
        {
            return;
        }

        _ = _entries.Remove(entry.Object);
        var place = PlaceOf(entry.Object);
        if (ReferenceEquals(_near[place], entry))
        {
            _near[place] = null;
        }

        if (ReferenceEquals(_near[place + Places], entry))
        {
            _near[place + Places] = null;
        }

        // the entry can be the next object's, which starts with nothing of this one.
        entry.Object = default;
        entry.Subscribes = false;
        if (entry.Count == 0 && !entry.IsIndexed)
        {
            _spare = entry;
        }
    }

    /// <summary>
    /// Stops counting the references to every object. An object that has an instance keeps it (<see cref="DestroyInstances"/>).
    /// </summary>
    public void StopCounting()
    {
        // a dictionary can be removed from while it is enumerated.
        foreach (var entry in _entries.Values)
        {
            entry.IsCounted = false;
            RemoveIfUnused(entry);
        }
    }

    /// <summary>
    /// Destroys the instance of every object, freeing the addresses its fields were given.
    /// </summary>
    public void DestroyInstances()
    {
        foreach (var entry in _entries.Values)
        {
            if (entry.Instance is { } instance)
            {
                Destroy(entry, instance);
            }
        }

        // a dictionary that is emptied one by one is still enumerated over the most it ever held.
        if (_entries.Count == 0)
        {
            _entries.Clear();
        }
    }

    /// <summary>
    /// Destroys the instance of an object, freeing the addresses its fields were given.
    /// </summary>
    /// <param name="id">The object's identity.</param>
    /// <returns><see langword="false"/> when the object has no instance.</returns>
    public bool TryDestroyInstance(VBRuntimeObjectId id)
    {
        if (!TryGet(id, out var entry) || entry.Instance is not { } instance)
        {
            return false;
        }

        Destroy(entry, instance);
        return true;
    }

    private void Destroy(ObjectHolders entry, ObjectInstance instance)
    {
        entry.Instance = null;
        RemoveIfUnused(entry);
        instance.ReleaseAll();
    }
}
