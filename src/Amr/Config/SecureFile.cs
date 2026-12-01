using System.Text;

namespace Amr.Config;

/// <summary>Writes amr's files readable only by the current user (0600 on macOS/Linux).</summary>
public static class SecureFile
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/>.</summary>
    public static void WriteAllText(string path, string content)
    {
        AppPaths.EnsureDirectoryFor(path);
        var tmp = path + ".tmp";
        using (var stream = Create(tmp))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
        }

        File.Move(tmp, path, overwrite: true);
        Restrict(path);
    }

    /// <summary>Creates (or truncates) a file with owner-only permissions.</summary>
    public static FileStream Create(string path)
    {
        AppPaths.EnsureDirectoryFor(path);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnly;
        }

        var stream = new FileStream(path, options);
        Restrict(path);
        return stream;
    }

    /// <summary>Tightens an existing file to owner-only permissions (no-op on Windows or if it does not exist).</summary>
    public static void Restrict(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            try
            {
                File.SetUnixFileMode(path, OwnerOnly);
            }
            catch (UnauthorizedAccessException)
            {
                // Not our file; leave it.
            }
        }
    }
}
