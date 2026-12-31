using RDCore.LanguageServer.Workspace;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The count of a <see cref="CountedMap{TKey, TValue}"/> moves with each change, and only once the change is made.
/// </summary>
[TestClass]
public sealed class CountedMapTests
{
    // a key that notes the count each time the map looks for it, which it does to make a change.
    private sealed class Watching(CountedMap<Watching, int> map)
    {
        public List<long> Seen { get; } = [];

        public override int GetHashCode()
        {
            Seen.Add(map.Changes);
            return 1;
        }

        public override bool Equals(object? obj) => ReferenceEquals(this, obj);
    }

    [TestMethod]
    [DataRow("written")]
    [DataRow("removed")]
    [DataRow("updated")]
    [DataRow("added or updated")]
    public void TheCount_MovesAfterTheChange(string what)
    {
        var map = new CountedMap<Watching, int>();
        var key = new Watching(map);
        map[key] = 1;
        var before = map.Changes;
        key.Seen.Clear();

        switch (what)
        {
            case "written":
                map[key] = 2;
                break;
            case "removed":
                Assert.IsTrue(map.TryRemove(key));
                break;
            case "updated":
                Assert.IsTrue(map.TryUpdate(key, 2, 1));
                break;
            default:
                map.AddOrUpdate(key, 2, (_, _) => 2);
                break;
        }

        Assert.AreNotEqual(before, map.Changes, $"an entry {what} is a change");
        Assert.IsNotEmpty(key.Seen);
        Assert.IsTrue(key.Seen.All(seen => seen == before), $"the count moved before the entry was {what}");
    }
}
