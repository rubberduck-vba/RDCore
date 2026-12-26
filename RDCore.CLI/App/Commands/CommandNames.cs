namespace RDCore.CLI.App.Commands;

internal static class CommandNames
{
    public static (string Name, string Alias) DescribeExtensionCommand = ("describe-ext", "x");
    public static (string Name, string Alias) NewWorkspaceCommand = ("new", "n");
    public static (string Name, string Alias) ExportLibraryCommand = ("export-library", "xl");
    public static (string Name, string Alias) BenchCommand = ("bench", "b");
    public static (string Name, string Alias) BenchMsVbaCommand = ("bench-msvba", "bm");
    public static (string Name, string Alias) CompilationCommand = ("compilation", "cc");
    public static (string Name, string Alias) BuildCommand = ("build", "bd");
    public static (string Name, string Alias) ComposeCommand = ("compose", "co");
    public static (string Name, string Alias) RunCommand = ("run", "r");
    public static (string Name, string Alias) ConfigCommand = ("config", "configure");
    public static (string Name, string Alias) ImportProjectCommand = ("import", "i");
    public static (string Name, string Alias) PortCommand = ("port", "p");
    public const string InstallCommand = "install";
    public const string UninstallCommand = "uninstall";
    public const string ExtensionsCommand = "extensions";
    public const string PublishExtensionCommand = "publish-ext";
    public const string LoginCommand = "login";
    public const string LogoutCommand = "logout";
    public const string McpCommand = "mcp";
    public static (string Name, string Alias) SplashCommand = ("splash", "s");
}
