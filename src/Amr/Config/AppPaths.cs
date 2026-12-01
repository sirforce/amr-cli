namespace Amr.Config;

/// <summary>
/// Per-user locations for configuration and state, following platform conventions:
/// XDG directories on Linux/macOS, %APPDATA% / %LOCALAPPDATA% on Windows.
/// Set <c>AMR_HOME</c> to put everything under a single directory instead.
/// </summary>
public static class AppPaths
{
    private const string AppName = "amr";

    public static string ConfigDirectory => Resolve(
        windows: Environment.SpecialFolder.ApplicationData,
        xdgVariable: "XDG_CONFIG_HOME",
        xdgFallback: ".config");

    public static string StateDirectory => Resolve(
        windows: Environment.SpecialFolder.LocalApplicationData,
        xdgVariable: "XDG_STATE_HOME",
        xdgFallback: Path.Combine(".local", "state"));

    public static string ConfigFile => Path.Combine(ConfigDirectory, "config.json");

    public static string HistoryFile => Path.Combine(StateDirectory, "history");

    public static string LastHostFile => Path.Combine(StateDirectory, "last-host");

    public static string AuthRecordFile(string key) => Path.Combine(StateDirectory, $"auth-{key}.json");

    private static string Resolve(Environment.SpecialFolder windows, string xdgVariable, string xdgFallback)
    {
        var home = Environment.GetEnvironmentVariable("AMR_HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            return home;
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(windows), AppName);
        }

        var xdg = Environment.GetEnvironmentVariable(xdgVariable);
        var root = !string.IsNullOrWhiteSpace(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), xdgFallback);
        return Path.Combine(root, AppName);
    }

    /// <summary>Creates the directory for <paramref name="filePath"/> with user-only permissions where supported.</summary>
    public static void EnsureDirectoryFor(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(dir) || Directory.Exists(dir))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
        }
        else
        {
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
