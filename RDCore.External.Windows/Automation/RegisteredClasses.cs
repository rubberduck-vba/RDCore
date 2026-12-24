using Microsoft.Win32;
using RDCore.External.Automation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;

namespace RDCore.External.Windows.Automation;

/// <summary>
/// The names the classes of a Windows machine are registered under.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class RegisteredClasses
{
    // the names whose own registration says the class: a class can have names its registration doesn't list (MSXML.DOMDocument is Microsoft.XMLDOM's
    // class). A name is of the class it is registered for and of those Windows forwards that one to. Read once in the life of the process, when the first
    // name is asked for: there are some thousands.
    private static readonly Lazy<ILookup<Guid, string>> NamesByClass = new(() => Registry.ClassesRoot.GetSubKeyNames()
        .Where(name => !name.StartsWith('.'))
        .Select(name => (Name: name, IsAClass: Guid.TryParse(ValueOf($@"{name}\CLSID"), out var classId), ClassId: classId))
        .Where(known => known.IsAClass)
        .SelectMany(known => MadeFor(known.ClassId, out _).Select(classId => (ClassId: classId, known.Name)))
        .ToLookup(known => known.ClassId, known => known.Name));

    // how many times a class is forwarded at most: on the machines looked at, once.
    private const int MostForwarded = 8;

    private const int Unspecified = unchecked((int)0x80004005);

    /// <summary>
    /// Every name registered for the class that <paramref name="name"/> is, and for the class Windows makes in its place where it forwards it
    /// (<c>TreatAs</c>): those a class lists as its own, and those that name it.
    /// </summary>
    /// <param name="name">A programmatic identifier, or a class identifier in braces.</param>
    /// <returns>The names; <see langword="null"/> when <paramref name="name"/> is a programmatic identifier that no class has.</returns>
    /// <exception cref="AutomationException">Windows does not say which class it makes.</exception>
    public static IReadOnlyList<string>? NamesOf(string name)
    {
        if (!Guid.TryParseExact(name, "B", out var classId))
        {
            // read as the calls that make an object of it read it (ComAutomationServer).
            if (Type.GetTypeFromProgID(name, throwOnError: false) is not { } type)
            {
                return null;
            }

            classId = type.GUID;
        }

        var classes = MadeFor(classId, out var failure);
        if (failure < 0)
        {
            throw new AutomationException(failure, $"Which class is made for '{name}' is not known.");
        }

        return [.. classes.SelectMany(OwnNamesOf).Concat(classes.SelectMany(made => NamesByClass.Value[made])).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    // the names a class lists as its own.
    private static IEnumerable<string> OwnNamesOf(Guid classId)
        => new[] { ValueOf($@"CLSID\{classId:B}\ProgID"), ValueOf($@"CLSID\{classId:B}\VersionIndependentProgID") }.OfType<string>();

    // a class, and each that Windows forwards it to in turn. failure is negative when where it ends can't be told.
    private static List<Guid> MadeFor(Guid classId, out int failure)
    {
        List<Guid> classes = [classId];
        while ((failure = CoGetTreatAsClass(classes[^1], out var next)) == 0 && !classes.Contains(next))
        {
            if (classes.Count > MostForwarded)
            {
                failure = Unspecified;
                break;
            }

            classes.Add(next);
        }

        return classes;
    }

    // S_OK and the class it is forwarded to, or S_FALSE for a class that isn't.
    [DllImport("ole32.dll")]
    private static extern int CoGetTreatAsClass(in Guid classId, out Guid forwarded);

    // the default value of a key of the classes; null when it has none, or can't be read.
    private static string? ValueOf(string path)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(path);
            return key?.GetValue(null) as string;
        }
        catch (Exception failure) when (failure is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
