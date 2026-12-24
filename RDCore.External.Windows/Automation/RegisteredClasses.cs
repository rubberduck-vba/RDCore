using Microsoft.Win32;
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
    // class). Read once in the life of the process, when the first name is asked for: there are some thousands.
    private static readonly Lazy<ILookup<Guid, string>> NamesByClass = new(() => Registry.ClassesRoot.GetSubKeyNames()
        .Where(name => !name.StartsWith('.'))
        .Select(name => (Name: name, IsAClass: Guid.TryParse(ValueOf($@"{name}\CLSID"), out var classId), ClassId: classId))
        .Where(known => known.IsAClass)
        .ToLookup(known => known.ClassId, known => known.Name));

    /// <summary>
    /// Every name registered for the class that <paramref name="name"/> is: those the class lists as its own, and those that name it.
    /// </summary>
    /// <param name="name">A programmatic identifier, or a class identifier in braces.</param>
    /// <returns>The names; <see langword="null"/> when <paramref name="name"/> is a programmatic identifier that no class has.</returns>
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

        string?[] own = [ValueOf($@"CLSID\{classId:B}\ProgID"), ValueOf($@"CLSID\{classId:B}\VersionIndependentProgID")];
        return [.. own.OfType<string>().Concat(NamesByClass.Value[classId]).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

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
