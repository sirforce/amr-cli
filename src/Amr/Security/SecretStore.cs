using System.Diagnostics;
using System.Text;
using Amr.Config;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Amr.Security;

/// <summary>Stores secrets (access keys) outside amr's config files.</summary>
public interface ISecretStore
{
    /// <summary>Human-readable name of the backing store, e.g. "macOS Keychain".</summary>
    string Description { get; }

    string? Get(string name);

    void Set(string name, string secret);

    /// <summary>Deletes the secret. Returns false if there was nothing to delete.</summary>
    bool Remove(string name);
}

/// <summary>
/// The operating system's credential store: the login Keychain on macOS, the Secret Service (libsecret /
/// GNOME Keyring / KWallet) on Linux, and a DPAPI-encrypted file (bound to the Windows user) on Windows.
/// Uses the same Microsoft library that protects Azure CLI and MSAL token caches.
/// </summary>
public sealed class OsSecretStore : ISecretStore
{
    private const string Service = "amr";
    private static readonly TraceSource Trace = new("amr.secrets", SourceLevels.Off);

    public static OsSecretStore Instance { get; } = new();

    public string Description =>
        OperatingSystem.IsMacOS() ? "macOS Keychain"
        : OperatingSystem.IsWindows() ? "Windows (DPAPI-encrypted, current user)"
        : "Secret Service keyring (libsecret)";

    public string? Get(string name)
    {
        try
        {
            var data = Open(name).ReadData();
            return data is { Length: > 0 } ? Encoding.UTF8.GetString(data) : null;
        }
        catch (Exception ex) when (ex is MsalCachePersistenceException or IOException or InvalidOperationException or DllNotFoundException)
        {
            throw Unavailable(ex);
        }
    }

    public void Set(string name, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        try
        {
            var storage = Open(name);
            storage.VerifyPersistence();
            storage.WriteData(Encoding.UTF8.GetBytes(secret));
        }
        catch (Exception ex) when (ex is MsalCachePersistenceException or IOException or InvalidOperationException or DllNotFoundException)
        {
            throw Unavailable(ex);
        }
    }

    public bool Remove(string name)
    {
        var existed = Get(name) is not null;
        Open(name).Clear(ignoreExceptions: true);
        TryDelete(FilePath(name));
        return existed;
    }

    private static Storage Open(string name)
    {
        var file = FilePath(name);
        AppPaths.EnsureDirectoryFor(file);
        var properties = new StorageCreationPropertiesBuilder(Path.GetFileName(file), Path.GetDirectoryName(file)!)
            .WithMacKeyChain(Service, name)
            .WithLinuxKeyring(
                schemaName: "dev.amr.secret",
                collection: "default",
                secretLabel: $"amr: {name}",
                attribute1: new KeyValuePair<string, string>("service", Service),
                attribute2: new KeyValuePair<string, string>("name", name))
            .Build();
        return Storage.Create(properties, Trace);
    }

    /// <summary>On Windows this file holds the DPAPI-encrypted secret; elsewhere it is only a lock/marker file.</summary>
    private static string FilePath(string name)
    {
        // Hash the name so distinct names can never map to the same file (and nothing in it can traverse paths).
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..32];
        return Path.Combine(AppPaths.StateDirectory, "secrets", $"{hash}.bin");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private AmrException Unavailable(Exception ex) => new(
        $"The OS credential store ({Description}) is not available: {ex.Message.Split('\n')[0]}. " +
        "Use an environment variable (--access-key-env) instead.",
        ExitCodes.Usage,
        ex);
}

/// <summary>Names under which amr stores secrets.</summary>
public static class SecretNames
{
    public static string ProfileAccessKey(string profile) => $"profile:{profile.ToLowerInvariant()}";
}

/// <summary>The secret store amr uses; replaceable in tests.</summary>
public static class SecretStores
{
    internal static ISecretStore? Override { get; set; }

    public static ISecretStore Current => Override ?? OsSecretStore.Instance;
}
