namespace RDCore.LanguageServer.Workspace.Services;

internal static class UriExtensions
{
    public static Uri ToUri(this string Uri) => new(Uri);
}
